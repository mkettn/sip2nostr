using Serilog;
using Sip2Nostr.CallerList;
using Sip2Nostr.Config;
using Sip2Nostr.Stages;
using Sip2Nostr.Voicemail;

namespace Sip2Nostr.Pipeline;

// Built once from config, then run for every incoming call: each stage in
// order until one is Done, then the call is hung up whatever happened. If
// every stage continues, the call is left ringing until the caller gives
// up. See docs/pipeline.md.
public sealed class CallPipeline(IReadOnlyList<ICallStage> stages, ILogger logger)
{
    // SipCallSource carries one call at a time, so the latest call is the
    // only one DrainAsync can have to wait for.
    private Task _current = Task.CompletedTask;

    public IReadOnlyList<ICallStage> Stages => stages;

    public static CallPipeline Build(AppConfig config, VoicemailSender voicemailSender, bool deliveryRequiresPcm, ILogger logger)
    {
        if (!config.Nostr.Enabled)
        {
            return new CallPipeline(
                [new LocalTestAudioStage(config.Sip.TestSound, config.ConfigDirectory, logger.ForContext<LocalTestAudioStage>())],
                logger.ForContext<CallPipeline>());
        }

        var stages = new List<ICallStage>();
        if (config.HoldActive)
        {
            // Only classifies (denyUnlisted: false) and stays quiet:
            // SipCallSource's gate already logged this call's verdict.
            var holdGate = new CallerListGate(
                [new ConfigCallerListProvider(config.CallerList, denyUnlisted: false, Serilog.Core.Logger.None)],
                Serilog.Core.Logger.None);
            stages.Add(new HoldStage(config.Hold, holdGate, voicemailSender.Enqueue, config.ConfigDirectory, logger.ForContext<HoldStage>()));
        }

        stages.Add(new NosCallStage(
            config.Nostr,
            config.WebRtc,
            config.Voicemail.Enabled ? config.Voicemail.RingTimeoutSeconds : null,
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

        return new CallPipeline(stages, logger.ForContext<CallPipeline>());
    }

    public Task HandleAsync(Call call, CancellationToken ct) => _current = RunAsync(call, ct);

    // Gives a call that's mid-hangup or mid-recording at shutdown up to
    // grace to finish - see docs/propagating-to-nostr.md.
    public async Task DrainAsync(TimeSpan grace)
    {
        if (_current.IsCompleted)
        {
            return;
        }

        logger.Information("Waiting up to {GraceSeconds}s for the current call to finish shutting down.", grace.TotalSeconds);
        await Task.WhenAny(_current, Task.Delay(grace));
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
            await call.HangupAsync();
        }
    }
}
