namespace Sip2Nostr.Pipeline;

public enum StageResult
{
    // The call goes on to the next stage - still ringing, unless this
    // stage answered it (see Call.cs).
    Continue,

    // This stage dealt with the call; nothing after it runs.
    Done,
}

// One step of the CallPipeline - see docs/pipeline.md.
public interface ICallStage
{
    Task<StageResult> RunAsync(Call call, CancellationToken ct);
}
