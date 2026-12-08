using System.Globalization;
using System.Text.RegularExpressions;
using Sip2Nostr.CallerList;
using Sip2Nostr.Config;

namespace Sip2Nostr.Payment;

// What a verified PayPal IPN message means for a hold - see
// docs/payment.md for the fields that are checked and why.
public static partial class PayPalIpn
{
    public static Dictionary<string, string> ParseForm(string body)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            var key = Decode(separator < 0 ? pair : pair[..separator]);
            fields[key] = separator < 0 ? string.Empty : Decode(pair[(separator + 1)..]);
        }

        return fields;
    }

    // Returns the phone numbers in the payment's note, or null with the
    // reason it doesn't count.
    public static IReadOnlyList<string>? PaidNumbers(IReadOnlyDictionary<string, string> fields, PayPalConfig config, out string reason)
    {
        if (Field(fields, "payment_status") != "Completed")
        {
            reason = $"payment status is \"{Field(fields, "payment_status")}\", not \"Completed\"";
            return null;
        }

        if (!IsForReceiver(fields, config))
        {
            reason = "it was paid to another account";
            return null;
        }

        if (Field(fields, "mc_currency") != config.Currency)
        {
            reason = $"it is in {Field(fields, "mc_currency")}, not {config.Currency}";
            return null;
        }

        if (!decimal.TryParse(Field(fields, "mc_gross"), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) ||
            amount < (decimal)config.MinAmount!.Value)
        {
            reason = $"{Field(fields, "mc_gross")} {config.Currency} is less than {config.MinAmount} {config.Currency}";
            return null;
        }

        // PayPal documents memo for the note, and transaction_subject as
        // "a note or memo" in newer messages; which one a payment from the
        // app fills isn't documented, so both are read.
        var numbers = NumbersInNote(Field(fields, "memo")).Concat(NumbersInNote(Field(fields, "transaction_subject"))).Distinct().ToList();
        if (numbers.Count == 0)
        {
            reason = "its note holds no phone number";
            return null;
        }

        reason = string.Empty;
        return numbers;
    }

    // For logs: the txn_id, or the ipn_track_id of a notification that
    // has none, such as a subscription sign-up.
    public static string NotificationId(IReadOnlyDictionary<string, string> fields) =>
        Field(fields, "txn_id") is { Length: > 0 } transactionId ? transactionId
        : Field(fields, "ipn_track_id") is { Length: > 0 } trackId ? $"ipn_track_id {trackId}"
        : "without an id";

    public static bool IsForReceiver(IReadOnlyDictionary<string, string> fields, PayPalConfig config) =>
        string.Equals(Field(fields, "receiver_email"), config.ReceiverEmail, StringComparison.OrdinalIgnoreCase);

    public static PaymentNotice Notice(
        IReadOnlyDictionary<string, string> fields,
        DateTimeOffset receivedAt,
        IReadOnlyList<string>? paidNumbers,
        string reason,
        SkippedHold? skipped)
    {
        var payerName = $"{Field(fields, "first_name")} {Field(fields, "last_name")}".Trim();
        return new PaymentNotice
        {
            TransactionId = OrNull(Field(fields, "txn_id")),
            ParentTransactionId = OrNull(Field(fields, "parent_txn_id")),
            TransactionType = OrNull(Field(fields, "txn_type")),
            Status = OrNull(Field(fields, "payment_status")),
            ReasonCode = OrNull(Field(fields, "reason_code")),
            Amount = OrNull(Field(fields, "mc_gross")),
            Currency = OrNull(Field(fields, "mc_currency")),
            PayerName = OrNull(payerName),
            PayerEmail = OrNull(Field(fields, "payer_email")),
            Note = OrNull(Field(fields, "memo")),
            TransactionSubject = OrNull(Field(fields, "transaction_subject")),
            ReceivedAt = receivedAt,
            Outcome = paidNumbers is null ? PaymentOutcome.NotCounted : skipped is null ? PaymentOutcome.KeptForNextCall : PaymentOutcome.HoldSkipped,
            Reason = paidNumbers is null ? reason : null,
            PhoneNumbers = paidNumbers,
            CallId = skipped?.CallId,
            CallerNumber = skipped?.CallerNumber,
        };
    }

    public static IEnumerable<string> NumbersInNote(string note) =>
        PhoneNumberPattern().Matches(note.Replace("(0)", string.Empty, StringComparison.Ordinal))
            .Select(candidate => PhoneNumberNormalizer.Normalize(candidate.Value))
            .Where(number => number.TrimStart('0').Length >= PaymentGate.MinNumberDigits);

    private static string? OrNull(string value) => value.Length == 0 ? null : value;

    private static string Field(IReadOnlyDictionary<string, string> fields, string key) =>
        fields.TryGetValue(key, out var value) ? value : string.Empty;

    private static string Decode(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));

    [GeneratedRegex(@"\+?\d[\d\s\-/().]*\d")]
    private static partial Regex PhoneNumberPattern();
}
