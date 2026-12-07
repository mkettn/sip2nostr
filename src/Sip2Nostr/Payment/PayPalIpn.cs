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

    // Returns the phone number the payment pays for, or null with the
    // reason it doesn't count.
    public static string? PaidNumber(IReadOnlyDictionary<string, string> fields, PayPalConfig config, out string reason)
    {
        if (Field(fields, "payment_status") != "Completed")
        {
            reason = $"payment status is \"{Field(fields, "payment_status")}\", not \"Completed\"";
            return null;
        }

        if (!string.Equals(Field(fields, "receiver_email"), config.ReceiverEmail, StringComparison.OrdinalIgnoreCase))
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

        var number = NumberInNote(Field(fields, "memo"));
        if (number is null)
        {
            reason = "its note holds no phone number";
            return null;
        }

        reason = string.Empty;
        return number;
    }

    public static string? NumberInNote(string note)
    {
        foreach (Match candidate in PhoneNumberPattern().Matches(note))
        {
            var number = PhoneNumberNormalizer.Normalize(candidate.Value);
            if (number.TrimStart('0').Length >= PaymentGate.MinNumberDigits)
            {
                return number;
            }
        }

        return null;
    }

    private static string Field(IReadOnlyDictionary<string, string> fields, string key) =>
        fields.TryGetValue(key, out var value) ? value : string.Empty;

    private static string Decode(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));

    [GeneratedRegex(@"\+?\d[\d\s\-/().]*\d")]
    private static partial Regex PhoneNumberPattern();
}
