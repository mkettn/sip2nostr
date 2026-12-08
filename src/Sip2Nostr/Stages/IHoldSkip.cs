using Sip2Nostr.Pipeline;

namespace Sip2Nostr.Stages;

public interface IHoldSkip
{
    // Completes when the call's hold may end early. Cancelled through ct
    // once the hold ends some other way.
    Task WhenSkippedAsync(Call call, CancellationToken ct);
}
