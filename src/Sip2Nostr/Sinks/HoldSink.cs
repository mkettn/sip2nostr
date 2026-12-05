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
    Action<SendJob> enqueueNotice,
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

        var (soundPath, delay) = PlanHold();
        if (delay <= TimeSpan.Zero)
        {
            logger.Warning("Nothing to hold call {CallId} with (no usable sound and no delay_seconds); not holding.", call.CallId);
            return false;
        }

        if (!await call.AnswerAsync())
        {
            logger.Information("Caller {CallerNumber} was gone before call {CallId} could be held.", call.CallerNumber, call.CallId);
            enqueueNotice(new MissedCallNoticeJob(call.CallerNumber, call.CallId));
            return true;
        }

        logger.Information("Holding call {CallId} from {CallerNumber} for {DelaySeconds:F1}s.", call.CallId, call.CallerNumber, delay.TotalSeconds);
        enqueueNotice(new HoldNoticeJob(call.CallerNumber, call.CallId, (int)Math.Ceiling(delay.TotalSeconds)));

        try
        {
            await HoldAsync(call, soundPath, delay, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The caller is already answered, so letting this reach CallHub
            // would hang them up and the callee would never be rung.
            logger.Warning(exception, "Playing the hold sound failed for call {CallId}; ringing over Nostr now.", call.CallId);
            return false;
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
            enqueueNotice(new MissedCallNoticeJob(call.CallerNumber, call.CallId));
            return true;
        }

        logger.Information("Hold for call {CallId} is over; ringing over Nostr.", call.CallId);
        return false;
    }

    // ConfigLoader already proved the sound resolves, but a decoded Opus is
    // cached under the temp dir and can be cleaned up since startup. A
    // fixed delay then degrades to silence; without one the hold has no
    // length (zero delay), so it's skipped.
    private (string? SoundPath, TimeSpan Delay) PlanHold()
    {
        string? soundPath = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(holdConfig.Sound))
            {
                soundPath = SoundFileResolver.Resolve(holdConfig.Sound, configDirectory, logger);
            }

            if (holdConfig.DelaySeconds is int seconds)
            {
                return (soundPath, TimeSpan.FromSeconds(seconds));
            }

            return soundPath is null ? (null, TimeSpan.Zero) : (soundPath, HoldDelay.OfSoundFile(soundPath));
        }
        catch (IOException exception)
        {
            logger.Warning(exception, "Hold sound {Sound} could not be read.", holdConfig.Sound);
            return (null, holdConfig.DelaySeconds is int seconds ? TimeSpan.FromSeconds(seconds) : TimeSpan.Zero);
        }
    }

    private async Task HoldAsync(Call call, string? soundPath, TimeSpan delay, CancellationToken ct)
    {
        // Linked rather than ct itself so the "stop waiting" task below
        // can be released when the hold ends, instead of leaving a
        // registration on the process-lifetime token for every call.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Stream? stream = null;
        var source = new AudioExtrasSource(new AudioEncoder(), new AudioSourceOptions { AudioSource = AudioSourcesEnum.Silence });
        source.SetAudioSourceFormat(call.AudioFormat);
        source.OnAudioSourceEncodedSample += call.Audio.SendEncodedSample;

        try
        {
            await source.StartAudio();

            // Played once with no fixed delay (its end is the delay); with
            // one, the Music source loops until the timer ends the hold.
            Task finished;
            if (holdConfig.DelaySeconds is null)
            {
                stream = File.OpenRead(soundPath!);
                finished = source.SendAudioFromStream(stream, AudioSamplingRatesEnum.Rate8KHz);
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

                finished = Task.Delay(delay, stop.Token);
            }

            await Task.WhenAny(finished, call.WhenRemoteHungUp, Task.Delay(Timeout.Infinite, stop.Token));
        }
        finally
        {
            stop.Cancel();
            source.CancelSendAudioFromStream();
            await source.CloseAudio();
            stream?.Dispose();
        }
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
