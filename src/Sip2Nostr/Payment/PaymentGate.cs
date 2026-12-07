using Serilog;
using Sip2Nostr.Pipeline;
using Sip2Nostr.Stages;

namespace Sip2Nostr.Payment;

// Skips the hold of a caller whose phone number came with a payment - see
// docs/payment.md.
public sealed class PaymentGate(TimeProvider time, ILogger logger) : IHoldSkip
{
    public static readonly TimeSpan UnclaimedLifetime = TimeSpan.FromHours(1);

    // Shorter numbers would let a few digits in a note match too many callers.
    public const int MinNumberDigits = 6;

    private readonly object _lock = new();
    private readonly List<(string CallerNumber, TaskCompletionSource Skip)> _waiting = [];
    private readonly List<(string PaidNumber, DateTimeOffset ReceivedAt)> _unclaimed = [];

    public Task WhenSkippedAsync(Call call, CancellationToken ct)
    {
        var skip = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            DropExpired();
            var paid = _unclaimed.FindIndex(payment => Matches(call.CallerNumber, payment.PaidNumber));
            if (paid >= 0)
            {
                _unclaimed.RemoveAt(paid);
                logger.Information("Call {CallId} from {CallerNumber} was paid for before its hold; skipping it.", call.CallId, call.CallerNumber);
                return Task.CompletedTask;
            }

            _waiting.Add((call.CallerNumber, skip));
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

    public void RecordPayment(string paidNumber)
    {
        lock (_lock)
        {
            var waiting = _waiting.FindIndex(waiting => Matches(waiting.CallerNumber, paidNumber));
            if (waiting >= 0)
            {
                var (callerNumber, skip) = _waiting[waiting];
                _waiting.RemoveAt(waiting);
                skip.TrySetResult();
                logger.Information("Payment received for {CallerNumber}; skipping their hold.", callerNumber);
                return;
            }

            DropExpired();
            _unclaimed.Add((paidNumber, time.GetUtcNow()));
            logger.Information(
                "Payment received for {PaidNumber}, who isn't on hold; it skips their next hold within {LifetimeMinutes} minutes.",
                paidNumber,
                UnclaimedLifetime.TotalMinutes);
        }
    }

    // The note is typed by the caller, so it may carry the national
    // trunk prefix ("030...") where the caller ID is international
    // ("4930..."): a match is the caller ID ending in the noted number.
    public static bool Matches(string callerNumber, string paidNumber)
    {
        var significant = paidNumber.StartsWith('0') ? paidNumber[1..] : paidNumber;
        return significant.Length >= MinNumberDigits && callerNumber.EndsWith(significant, StringComparison.Ordinal);
    }

    private void DropExpired()
    {
        var cutoff = time.GetUtcNow() - UnclaimedLifetime;
        _unclaimed.RemoveAll(payment => payment.ReceivedAt < cutoff);
    }
}
