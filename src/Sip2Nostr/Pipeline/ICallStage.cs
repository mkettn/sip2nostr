namespace Sip2Nostr.Pipeline;

public enum StageResult
{
    Continue,

    Done,
}

public interface ICallStage
{
    Task<StageResult> RunAsync(Call call, CancellationToken ct);
}
