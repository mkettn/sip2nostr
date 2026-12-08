using Serilog;
using Sip2Nostr.Pipeline;
using Sip2Nostr.Stages;

namespace Sip2Nostr.Payment;

// Skips the hold of a caller whose phone number came with a payment - see
// docs/payment.md.
public sealed record SkippedHold(string CallId, string CallerNumber);

public sealed class PaymentGate(TimeProvider time, ILogger logger) : IHoldSkip
{
    public static readonly TimeSpan UnclaimedLifetime = TimeSpan.FromHours(1);

    // Shorter numbers would let a few digits in a note match too many callers.
    public const int MinNumberDigits = 6;

    private readonly object _lock = new();
    private readonly List<(string CallId, string CallerNumber, TaskCompletionSource Skip)> _waiting = [];
    private readonly List<(IReadOnlyList<string> PaidNumbers, DateTimeOffset ReceivedAt)> _unclaimed = [];

    public Task WhenSkippedAsync(Call call, CancellationToken ct)
    {
        var skip = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            DropExpired();
            var paid = _unclaimed.FindIndex(payment => MatchesAny(call.CallerNumber, payment.PaidNumbers));
            if (paid >= 0)
            {
                _unclaimed.RemoveAt(paid);
                logger.Information("Call {CallId} from {CallerNumber} was paid for before its hold; skipping it.", call.CallId, call.CallerNumber);
                return Task.CompletedTask;
            }

            _waiting.Add((call.CallId, call.CallerNumber, skip));
        }

        // Settled under the lock, like RecordPayment's completion, so a
        // payment never lands on a wait that has already been cancelled.
        ct.Register(() =>
        {
            lock (_lock)
            {
                _waiting.RemoveAll(waiting => waiting.Skip == skip);
                skip.TrySetCanceled(ct);
            }
        });
        return skip.Task;
    }

    // A note can hold several numbers; the payment skips one hold of the
    // first caller any of them matches. Returns that call, or null when
    // the payment is kept for a later one.
    public SkippedHold? RecordPayment(IReadOnlyList<string> paidNumbers)
    {
        lock (_lock)
        {
            var waiting = _waiting.FindIndex(waiting => MatchesAny(waiting.CallerNumber, paidNumbers));
            if (waiting >= 0)
            {
                var (callId, callerNumber, skip) = _waiting[waiting];
                _waiting.RemoveAt(waiting);
                skip.TrySetResult();
                logger.Information("Payment received for {CallerNumber}; skipping the hold of call {CallId}.", callerNumber, callId);
                return new SkippedHold(callId, callerNumber);
            }

            DropExpired();
            _unclaimed.Add((paidNumbers, time.GetUtcNow()));
            logger.Information(
                "Payment received for {PaidNumbers}, who isn't on hold; it skips their next hold within {LifetimeMinutes} minutes.",
                paidNumbers,
                UnclaimedLifetime.TotalMinutes);
            return null;
        }
    }

    // The note is typed by the caller and the caller ID comes from the
    // trunk, so either may be national ("030...") while the other is
    // international ("4930..."): they match when one ends in the other,
    // trunk prefix dropped.
    public static bool Matches(string callerNumber, string paidNumber)
    {
        var caller = WithoutTrunkPrefix(callerNumber);
        var paid = WithoutTrunkPrefix(paidNumber);
        var (shorter, longer) = caller.Length <= paid.Length ? (caller, paid) : (paid, caller);
        return shorter.Length >= MinNumberDigits && longer.EndsWith(shorter, StringComparison.Ordinal);
    }

    private static bool MatchesAny(string callerNumber, IReadOnlyList<string> paidNumbers) =>
        paidNumbers.Any(paidNumber => Matches(callerNumber, paidNumber));

    private static string WithoutTrunkPrefix(string number) => number.StartsWith('0') ? number[1..] : number;

    private void DropExpired()
    {
        var cutoff = time.GetUtcNow() - UnclaimedLifetime;
        _unclaimed.RemoveAll(payment => payment.ReceivedAt < cutoff);
    }
}
