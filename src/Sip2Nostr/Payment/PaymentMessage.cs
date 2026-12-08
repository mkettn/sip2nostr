using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sip2Nostr.CallerList;
using Sip2Nostr.Config;

namespace Sip2Nostr.Payment;

// The JSON a payment DM from notifier_npub carries - see docs/payment.md
// for the structure.
public static partial class PaymentMessage
{
    public const string Type = "payment_received";

    // Returns the phone numbers in the payment's note, or null with the
    // reason it doesn't count.
    public static IReadOnlyList<string>? PaidNumbers(string content, PaymentConfig config, out string transactionId, out string reason)
    {
        transactionId = string.Empty;
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(content);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            reason = "it isn't JSON";
            return null;
        }

        if (root.ValueKind != JsonValueKind.Object || Text(root, "type") != Type)
        {
            reason = $"it isn't a \"{Type}\" message";
            return null;
        }

        transactionId = Text(root, "transaction_id") ?? string.Empty;
        if (transactionId.Length == 0)
        {
            reason = "it has no transaction_id";
            return null;
        }

        var currency = Text(root, "currency");
        if (currency != config.Currency)
        {
            reason = $"it is in {currency ?? "no currency"}, not {config.Currency}";
            return null;
        }

        if (Amount(root) is not decimal amount || amount < (decimal)config.MinAmount!.Value)
        {
            reason = $"its amount is missing or less than {config.MinAmount} {config.Currency}";
            return null;
        }

        var numbers = NumbersInNote(Text(root, "note") ?? string.Empty).Distinct().ToList();
        if (numbers.Count == 0)
        {
            reason = "its note holds no phone number";
            return null;
        }

        reason = string.Empty;
        return numbers;
    }

    public static IEnumerable<string> NumbersInNote(string note) =>
        PhoneNumberPattern().Matches(note.Replace("(0)", string.Empty, StringComparison.Ordinal))
            .Select(candidate => PhoneNumberNormalizer.Normalize(candidate.Value))
            .Where(number => number.TrimStart('0').Length >= PaymentGate.MinNumberDigits);

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // A string, so the amount reaches sip2nostr exactly as the payment
    // service stated it; a JSON number is accepted too.
    private static decimal? Amount(JsonElement root)
    {
        if (!root.TryGetProperty("amount", out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number)
        {
            return value.TryGetDecimal(out var number) ? number : null;
        }

        return value.ValueKind == JsonValueKind.String &&
            decimal.TryParse(value.GetString(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    [GeneratedRegex(@"\+?\d[\d\s\-/().]*\d")]
    private static partial Regex PhoneNumberPattern();
}
