namespace Sip2Nostr.Voicemail;

// Common base for anything VoicemailSender delivers as a Nostr DM to
// target_npub - see docs/voicemail.md.
public abstract record SendJob(string CallId, string CallerNumber);

// A missed call that produced no recording worth sending. See
// docs/voicemail.md for the exactly-one-job-per-call guarantee.
public sealed record MissedCallNoticeJob(string CallerNumber, string CallId) : SendJob(CallId, CallerNumber);

public sealed record HoldNoticeJob(string CallerNumber, string CallId, int DelaySeconds) : SendJob(CallId, CallerNumber);

// CallId is the call whose hold the payment skipped, or the PayPal
// transaction id when it skipped none.
public sealed record PaymentNoticeJob(string CallerNumber, string CallId, string Json) : SendJob(CallId, CallerNumber);
