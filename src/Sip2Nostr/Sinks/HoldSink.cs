using Serilog;
using SIPSorcery.Media;
using SIPSorceryMedia.Abstractions;
using Sip2Nostr.CallerList;
using Sip2Nostr.Config;
using Sip2Nostr.Hub;
using Sip2Nostr.Shared;
using Sip2Nostr.Voicemail;

namespace Sip2Nostr.Sinks;

// First in the Nostr chain when [hold] is enabled: answers a caller on
// neither list (see docs/hold.md), notifies target_npub, plays the hold
// sound, then declines so NosCallSink rings the callee. Answering here is
// the only way to play audio; NosCallSink's own AnswerAsync later sees the
// same outcome (see Call.cs). Handles the call (true) only when the caller
// is gone before the hold ends - there's nobody left to ring for.
public sealed class HoldSink(
    HoldConfig holdConfig,
    CallerListGate callerListGate,
    Action<SendJob> enqueueNotice,
    string configDirectory,
    ILogger logger) : ICallSink
{
    public async Task<bool> TryHandleAsync(Call call, CancellationToken ct)
    {
        if (await callerListGate.ClassifyAsync(call.CallerNumber, ct) != CallerStanding.Unlisted)
        {
            return false;
        }

        // ConfigLoader already proved the sound resolves, but a decoded
        // Opus is cached under the temp dir and can be cleaned up since
        // startup. A fixed delay then degrades to silence; without one the
        // hold has no length, so it's skipped.
        var soundPath = string.IsNullOrWhiteSpace(holdConfig.Sound)
            ? null
            : SoundFileResolver.Resolve(holdConfig.Sound, configDirectory, logger);
        var delay = holdConfig.DelaySeconds is int seconds
            ? TimeSpan.FromSeconds(seconds)
            : soundPath is null ? TimeSpan.Zero : HoldConfig.SoundLength(soundPath);
        if (delay <= TimeSpan.Zero)
        {
            logger.Warning("Call {CallId} not held: no usable sound and no delay_seconds.", call.CallId);
            return false;
        }

        if (!await call.AnswerAsync())
        {
            return CallerGone(call, "before it could be held");
        }

        logger.Information("Holding call {CallId} from {CallerNumber} for {DelaySeconds:F1}s.", call.CallId, call.CallerNumber, delay.TotalSeconds);
        enqueueNotice(new HoldNoticeJob(call.CallerNumber, call.CallId, (int)Math.Ceiling(delay.TotalSeconds)));

        try
        {
            await HoldAsync(call, soundPath, delay, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Already answered: letting this reach CallHub would hang the
            // caller up and the callee would never be rung.
            logger.Warning(exception, "Playing the hold sound failed for call {CallId}; ringing over Nostr now.", call.CallId);
            return false;
        }

        // Before WhenRemoteHungUp: SipCallSource completes that on shutdown
        // too - see docs/voicemail.md.
        if (ct.IsCancellationRequested)
        {
            return true;
        }

        return call.WhenRemoteHungUp.IsCompleted && CallerGone(call, "during the hold");
    }

    private bool CallerGone(Call call, string when)
    {
        logger.Information("Caller {CallerNumber} of call {CallId} was gone {When}.", call.CallerNumber, call.CallId, when);
        enqueueNotice(new MissedCallNoticeJob(call.CallerNumber, call.CallId));
        return true;
    }

    private async Task HoldAsync(Call call, string? soundPath, TimeSpan delay, CancellationToken ct)
    {
        // Linked so the "stop waiting" task can be released when the hold
        // ends, instead of leaving a registration on the process-lifetime
        // token for every call.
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
}
