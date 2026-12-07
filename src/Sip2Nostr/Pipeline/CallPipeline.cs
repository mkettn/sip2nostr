using System.Collections.Concurrent;
using Serilog;
using Sip2Nostr.CallerList;
using Sip2Nostr.Config;
using Sip2Nostr.Stages;
using Sip2Nostr.Voicemail;

namespace Sip2Nostr.Pipeline;

public sealed class CallPipeline(IReadOnlyList<ICallStage> stages, ILogger logger, CalleeLine? calleeLine = null)
{
    private readonly ConcurrentDictionary<string, Task> _running = new();

    public IReadOnlyList<ICallStage> Stages => stages;

    public static CallPipeline Build(
        AppConfig config,
        VoicemailSender voicemailSender,
        bool deliveryRequiresPcm,
        IHoldSkip? holdSkip,
        ILogger logger)
    {
        if (!config.Nostr.Enabled)
        {
            return new CallPipeline(
                [new LocalTestAudioStage(config.Sip.TestSound, config.ConfigDirectory, logger.ForContext<LocalTestAudioStage>())],
                logger.ForContext<CallPipeline>());
        }

        var stages = new List<ICallStage>();
        var calleeLine = new CalleeLine();
        if (config.HoldActive)
        {
            var holdGate = new CallerListGate(
                [new ConfigCallerListProvider(config.CallerList, denyUnlisted: false, Serilog.Core.Logger.None)],
                Serilog.Core.Logger.None);
            stages.Add(new HoldStage(config.Hold, holdGate, calleeLine, holdSkip, voicemailSender.Enqueue, config.ConfigDirectory, logger.ForContext<HoldStage>()));
        }

        stages.Add(new NosCallStage(
            config.Nostr,
            config.WebRtc,
            config.Voicemail.Enabled ? config.Voicemail.RingTimeoutSeconds : null,
            calleeLine,
            logger.ForContext<NosCallStage>()));

        if (config.Voicemail.Enabled)
        {
            stages.Add(new VoicemailStage(
                config.Voicemail,
                voicemailSender,
                deliveryRequiresPcm,
                config.ConfigDirectory,
                logger.ForContext<VoicemailStage>()));
        }

        return new CallPipeline(stages, logger.ForContext<CallPipeline>(), calleeLine);
    }

    public async Task HandleAsync(Call call, CancellationToken ct)
    {
        var run = RunAsync(call, ct);
        _running[call.CallId] = run;
        try
        {
            await run;
        }
        finally
        {
            _running.TryRemove(call.CallId, out _);
        }
    }

    public async Task DrainAsync(TimeSpan grace)
    {
        var running = _running.Values.Where(task => !task.IsCompleted).ToArray();
        if (running.Length == 0)
        {
            return;
        }

        logger.Information(
            "Waiting up to {GraceSeconds}s for {CallCount} call(s) to finish shutting down.",
            grace.TotalSeconds,
            running.Length);
        await Task.WhenAny(Task.WhenAll(running), Task.Delay(grace));
    }

    private async Task RunAsync(Call call, CancellationToken ct)
    {
        try
        {
            foreach (var stage in stages)
            {
                if (await stage.RunAsync(call, ct) == StageResult.Done)
                {
                    return;
                }
            }

            logger.Information(
                "No stage took call {CallId} from {CallerNumber}; leaving it ringing until the caller hangs up.",
                call.CallId,
                call.CallerNumber);
            await call.WhenRemoteHungUp;
        }
        catch (Exception exception)
        {
            logger.Error(exception, "Unhandled exception in the pipeline for call {CallId} from {CallerNumber}.", call.CallId, call.CallerNumber);
        }
        finally
        {
            // The stages release the line themselves; this catches a stage
            // that threw while holding it, which would otherwise keep every
            // later call from reaching the callee until a restart.
            calleeLine?.Release(call.CallId);
            await call.HangupAsync();
        }
    }
}
