namespace Sip2Nostr.Voicemail;

// Common base for anything VoicemailSender delivers as a Nostr DM to
// target_npub - see docs/voicemail.md.
public abstract record SendJob(string CallId, string CallerNumber)
{
    public virtual string Subject => $"call {CallId}";
}

// A missed call that produced no recording worth sending. See
// docs/voicemail.md for the exactly-one-job-per-call guarantee.
public sealed record MissedCallNoticeJob(string CallerNumber, string CallId) : SendJob(CallId, CallerNumber);

public sealed record HoldNoticeJob(string CallerNumber, string CallId, int DelaySeconds) : SendJob(CallId, CallerNumber);

// Not about one call: a payment may skip a hold, be kept for a later
// call, or count for none.
public sealed record PaymentNoticeJob(string NotificationId, string Json) : SendJob(NotificationId, string.Empty)
{
    public override string Subject => $"PayPal notification {NotificationId}";
}
