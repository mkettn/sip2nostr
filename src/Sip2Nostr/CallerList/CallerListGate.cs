using Serilog;

namespace Sip2Nostr.CallerList;

// The single dependency SipCallSource takes - it never sees a concrete
// ICallerListProvider, so wiring up an additional source later (CardDAV,
// Google contacts) is purely a SipCallSource construction-site change. Any
// provider denying blocks the call; otherwise it's allowed by default.
public enum CallerStanding
{
    Denied,
    Allowed,
    Unlisted,
}

public sealed class CallerListGate
{
    private readonly List<ICallerListProvider> _providers;
    private readonly ILogger _logger;

    public CallerListGate(IEnumerable<ICallerListProvider> providers, ILogger logger)
    {
        _providers = providers.ToList();
        _logger = logger;
    }

    public async Task<bool> IsAllowedAsync(string normalizedNumber, CancellationToken ct) =>
        await ClassifyAsync(normalizedNumber, ct) != CallerStanding.Denied;

    // Allowed means a provider positively allowed it (a whitelist match);
    // Unlisted means every provider had no opinion.
    public async Task<CallerStanding> ClassifyAsync(string normalizedNumber, CancellationToken ct)
    {
        var allowed = false;
        foreach (var provider in _providers)
        {
            var decision = await provider.EvaluateAsync(normalizedNumber, ct);
            _logger.Information(
                "Caller list provider {Provider} evaluated {CallerNumber} as {Decision}.",
                provider.GetType().Name,
                normalizedNumber,
                decision);

            if (decision == CallerListDecision.Deny)
            {
                return CallerStanding.Denied;
            }

            allowed |= decision == CallerListDecision.Allow;
        }

        return allowed ? CallerStanding.Allowed : CallerStanding.Unlisted;
    }
}
