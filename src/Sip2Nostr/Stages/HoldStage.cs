using Serilog;
using SIPSorcery.Media;
using SIPSorceryMedia.Abstractions;
using Sip2Nostr.CallerList;
using Sip2Nostr.Config;
using Sip2Nostr.Pipeline;
using Sip2Nostr.Shared;
using Sip2Nostr.Voicemail;

namespace Sip2Nostr.Stages;

public sealed class HoldStage(
    HoldConfig holdConfig,
    CallerListGate callerListGate,
    CalleeLine calleeLine,
    IHoldSkip? holdSkip,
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
            logger.Warning(exception, "Playing the hold sound failed for call {CallId}; ringing over Nostr now.", call.CallId);
            return StageResult.Continue;
        }

        // Before WhenRemoteHungUp, which shutdown completes too.
        if (ct.IsCancellationRequested)
        {
            calleeLine.Release(call.CallId);
            return StageResult.Done;
        }

        if (!call.WhenRemoteHungUp.IsCompleted)
        {
            return StageResult.Continue;
        }

        calleeLine.Release(call.CallId);
        logger.Information("Caller {CallerNumber} hung up while call {CallId} was on hold.", call.CallerNumber, call.CallId);
        enqueueNotice(new MissedCallNoticeJob(call.CallerNumber, call.CallId));
        return StageResult.Done;
    }

    private async Task HoldAsync(Call call, string? soundPath, TimeSpan delay, CancellationToken ct)
    {
        // Linked so ending the hold releases its registration on ct.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Stream? stream = null;
        Task? line = null;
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
                    LoopSound(source, soundPath);
                }

                finished = Task.Delay(delay, stop.Token);
            }

            // Cancelled as soon as the delay is over, not with the hold: a
            // payment for a caller now only waiting for the line must stay
            // unclaimed for their next call.
            using var stopSkip = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            var skipped = WhenSkippedAsync(call, stopSkip.Token);
            await Task.WhenAny(finished, call.WhenRemoteHungUp, skipped, Task.Delay(Timeout.Infinite, stop.Token));
            stopSkip.Cancel();
            if (call.WhenRemoteHungUp.IsCompleted || stop.IsCancellationRequested)
            {
                return;
            }

            if (skipped.IsCompletedSuccessfully)
            {
                logger.Information("Hold of call {CallId} skipped; ringing over Nostr early.", call.CallId);
            }

            line = calleeLine.AcquireAsync(call.CallId, stop.Token);
            if (!line.IsCompleted)
            {
                logger.Information("Callee is on another call; keeping call {CallId} on hold until they're free.", call.CallId);
                if (holdConfig.DelaySeconds is null)
                {
                    LoopSound(source, soundPath!);
                }

                await Task.WhenAny(line, call.WhenRemoteHungUp, Task.Delay(Timeout.Infinite, stop.Token));
            }
        }
        finally
        {
            stop.Cancel();

            // Settled first, so a wait that won the race against the cancel
            // has recorded its ownership before anything below can throw and
            // before the caller decides whether to release it.
            if (line is not null)
            {
                try
                {
                    await line;
                }
                catch (OperationCanceledException)
                {
                }
            }

            source.CancelSendAudioFromStream();
            await source.CloseAudio();
            stream?.Dispose();
        }
    }

    private async Task WhenSkippedAsync(Call call, CancellationToken ct)
    {
        if (holdSkip is not null)
        {
            try
            {
                await holdSkip.WhenSkippedAsync(call, ct);
                return;
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                logger.Warning(exception, "Checking whether call {CallId} may skip its hold failed; holding for the full delay.", call.CallId);
            }
        }

        await Task.Delay(Timeout.Infinite, ct);
    }

    private static void LoopSound(AudioExtrasSource source, string soundPath) =>
        source.SetSource(new AudioSourceOptions
        {
            AudioSource = AudioSourcesEnum.Music,
            MusicFile = soundPath,
            MusicInputSamplingRate = AudioSamplingRatesEnum.Rate8KHz,
        });
}
