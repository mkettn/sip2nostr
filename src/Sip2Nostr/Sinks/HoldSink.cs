using Serilog;
using SIPSorcery.Media;
using SIPSorceryMedia.Abstractions;
using Sip2Nostr.CallerList;
using Sip2Nostr.Config;
using Sip2Nostr.Hub;
using Sip2Nostr.Shared;
using Sip2Nostr.Voicemail;

namespace Sip2Nostr.Sinks;

// First in the Nostr chain when [hold] is enabled: answers a selected
// caller (see docs/hold.md), tells target_npub about the call over Nostr,
// plays the hold sound for the configured delay, then declines so
// NosCallSink rings the callee. The call is answered here rather than left
// ringing because the caller can only be played audio on an answered call;
// NosCallSink's own AnswerAsync later just sees the same, already-answered
// outcome (see Call.cs). Handles the call itself (true) only when the
// caller is gone before the hold finishes - there's nobody left to ring
// the callee for.
public sealed class HoldSink(
    HoldConfig holdConfig,
    CallerListGate callerListGate,
    VoicemailSender notifier,
    string configDirectory,
    ILogger logger) : ICallSink
{
    private readonly HashSet<string> _heldNumbers = holdConfig.Numbers
        .Select(PhoneNumberNormalizer.Normalize)
        .ToHashSet();

    public async Task<bool> TryHandleAsync(Call call, CancellationToken ct)
    {
        if (!await ShouldHoldAsync(call, ct))
        {
            return false;
        }

        string? soundPath = null;
        if (!string.IsNullOrWhiteSpace(holdConfig.Sound))
        {
            soundPath = SoundFileResolver.Resolve(holdConfig.Sound, configDirectory, logger);
        }

        // ConfigLoader already proved the sound resolves, but a decoded
        // Opus is cached under the temp dir and that can be cleaned up
        // since startup. With a fixed delay the hold falls back to silence;
        // without one it has no length, so skip it - a missed hold must
        // never cost the call its Nostr ring.
        if (soundPath is null && holdConfig.DelaySeconds is null)
        {
            logger.Warning("Hold sound for call {CallId} could not be used and no delay_seconds is set; not holding.", call.CallId);
            return false;
        }

        var delay = holdConfig.DelaySeconds is int seconds
            ? TimeSpan.FromSeconds(seconds)
            : HoldDelay.OfSoundFile(soundPath!);

        if (!await call.AnswerAsync())
        {
            logger.Information("Caller {CallerNumber} was gone before call {CallId} could be held.", call.CallerNumber, call.CallId);
            notifier.Enqueue(new MissedCallNoticeJob(call.CallerNumber, call.CallId));
            return true;
        }

        logger.Information("Holding call {CallId} from {CallerNumber} for {DelaySeconds:F1}s.", call.CallId, call.CallerNumber, delay.TotalSeconds);
        notifier.Enqueue(new HoldNoticeJob(call.CallerNumber, call.CallId, (int)Math.Ceiling(delay.TotalSeconds)));

        var source = new AudioExtrasSource(new AudioEncoder(), new AudioSourceOptions { AudioSource = AudioSourcesEnum.Silence });
        source.SetAudioSourceFormat(call.AudioFormat);
        source.OnAudioSourceEncodedSample += call.Audio.SendEncodedSample;

        try
        {
            await source.StartAudio();

            // Without a fixed delay the sound plays once and its end is the
            // delay; with one, the sound loops (Music source) until the
            // timer ends it.
            Task finished;
            if (holdConfig.DelaySeconds is null)
            {
                using var stream = File.OpenRead(soundPath!);
                finished = source.SendAudioFromStream(stream, AudioSamplingRatesEnum.Rate8KHz);
                await Task.WhenAny(finished, call.WhenRemoteHungUp, Task.Delay(Timeout.Infinite, ct));
            }
            else
            {
                if (soundPath is not null)
                {
                    source.SetSource(new AudioSourceOptions
                    {
                        AudioSource = AudioSourcesEnum.Music,
                        MusicFile = soundPath,
                        MusicInputSamplingRate = AudioSamplingRatesEnum.Rate8KHz,
                    });
                }

                finished = Task.Delay(delay, ct);
                await Task.WhenAny(finished, call.WhenRemoteHungUp);
            }
        }
        finally
        {
            source.CancelSendAudioFromStream();
            await source.CloseAudio();
        }

        // Checked before WhenRemoteHungUp: SipCallSource completes that on
        // shutdown too - see docs/voicemail.md.
        if (ct.IsCancellationRequested)
        {
            logger.Information("Stopped holding call {CallId} because shutdown was requested.", call.CallId);
            return true;
        }

        if (call.WhenRemoteHungUp.IsCompleted)
        {
            logger.Information("Caller {CallerNumber} hung up while call {CallId} was on hold.", call.CallerNumber, call.CallId);
            notifier.Enqueue(new MissedCallNoticeJob(call.CallerNumber, call.CallId));
            return true;
        }

        logger.Information("Hold for call {CallId} is over; ringing over Nostr.", call.CallId);
        return false;
    }

    private async Task<bool> ShouldHoldAsync(Call call, CancellationToken ct)
    {
        if (_heldNumbers.Contains(call.CallerNumber))
        {
            return true;
        }

        return holdConfig.Unlisted &&
            await callerListGate.ClassifyAsync(call.CallerNumber, ct) == CallerStanding.Unlisted;
    }
}
