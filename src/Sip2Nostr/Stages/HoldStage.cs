using Serilog;
using SIPSorcery.Media;
using SIPSorceryMedia.Abstractions;
using Sip2Nostr.CallerList;
using Sip2Nostr.Config;
using Sip2Nostr.Pipeline;
using Sip2Nostr.Shared;
using Sip2Nostr.Voicemail;

namespace Sip2Nostr.Stages;

// First on the Nostr pipeline when [hold] is enabled: answers a caller on
// neither list (see docs/hold.md), notifies target_npub, plays the hold
// sound, then declines so NosCallStage rings the callee. Answering here is
// the only way to play audio; NosCallStage's own AnswerAsync later sees the
// same outcome (see Call.cs). Handles the call (true) only when the caller
// is gone before the hold ends - there's nobody left to ring for.
public sealed class HoldStage(
    HoldConfig holdConfig,
    CallerListGate callerListGate,
    Action<SendJob> enqueueNotice,
    string configDirectory,
    ILogger logger) : ICallStage
{
    public async Task<StageResult> RunAsync(Call call, CancellationToken ct)
    {
        if (await callerListGate.ClassifyAsync(call.CallerNumber, ct) != CallerStanding.Unlisted)
        {
            return StageResult.Continue;
        }

        // The decoded-Opus cache under the temp dir can vanish after
        // ConfigLoader validated it: a fixed delay degrades to silence,
        // otherwise there is no length and the hold is skipped.
        var soundPath = string.IsNullOrWhiteSpace(holdConfig.Sound)
            ? null
            : SoundFileResolver.Resolve(holdConfig.Sound, configDirectory, logger);
        var delay = holdConfig.DelaySeconds is int seconds
            ? TimeSpan.FromSeconds(seconds)
            : soundPath is null ? TimeSpan.Zero : HoldConfig.SoundLength(soundPath);
        if (delay <= TimeSpan.Zero)
        {
            logger.Warning("Call {CallId} not held: no usable sound and no delay_seconds.", call.CallId);
            return StageResult.Continue;
        }

        if (!await call.AnswerAsync())
        {
            // Can't be answered at all (caller gone, or the source failed):
            // NosCallStage's own AnswerAsync sees the same outcome and ends
            // the call properly.
            logger.Information("Call {CallId} could not be answered for the hold.", call.CallId);
            return StageResult.Continue;
        }

        logger.Information("Holding call {CallId} from {CallerNumber} for {DelaySeconds:F1}s.", call.CallId, call.CallerNumber, delay.TotalSeconds);
        enqueueNotice(new HoldNoticeJob(call.CallerNumber, call.CallId, (int)Math.Ceiling(delay.TotalSeconds)));

        try
        {
            await HoldAsync(call, soundPath, delay, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Already answered: CallPipeline would hang up and never ring the callee.
            logger.Warning(exception, "Playing the hold sound failed for call {CallId}; ringing over Nostr now.", call.CallId);
            return StageResult.Continue;
        }

        // Before WhenRemoteHungUp, which shutdown completes too.
        if (ct.IsCancellationRequested)
        {
            return StageResult.Done;
        }

        if (!call.WhenRemoteHungUp.IsCompleted)
        {
            return StageResult.Continue;
        }

        logger.Information("Caller {CallerNumber} hung up while call {CallId} was on hold.", call.CallerNumber, call.CallId);
        enqueueNotice(new MissedCallNoticeJob(call.CallerNumber, call.CallId));
        return StageResult.Done;
    }

    private async Task HoldAsync(Call call, string? soundPath, TimeSpan delay, CancellationToken ct)
    {
        // Linked so ending the hold releases its registration on ct.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Stream? stream = null;
        var source = new AudioExtrasSource(new AudioEncoder(), new AudioSourceOptions { AudioSource = AudioSourcesEnum.Silence });
        source.SetAudioSourceFormat(call.AudioFormat);
        source.OnAudioSourceEncodedSample += call.Audio.SendEncodedSample;

        try
        {
            await source.StartAudio();

            // Without a fixed delay the sound plays once and its end is the
            // delay; with one it loops until the timer ends the hold.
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
