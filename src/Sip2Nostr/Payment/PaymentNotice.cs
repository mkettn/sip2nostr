using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sip2Nostr.Payment;

public static class PaymentOutcome
{
    public const string HoldSkipped = "hold_skipped";
    public const string KeptForNextCall = "kept_for_next_call";
    public const string NotCounted = "not_counted";
}

// The JSON a payment DM to target_npub carries - see docs/payment.md for
// every field.
public sealed record PaymentNotice
{
    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    [JsonPropertyName("type")]
    public string Type { get; init; } = "paypal_payment";

    [JsonPropertyName("transaction_id")]
    public string? TransactionId { get; init; }

    [JsonPropertyName("parent_transaction_id")]
    public string? ParentTransactionId { get; init; }

    [JsonPropertyName("transaction_type")]
    public string? TransactionType { get; init; }

    [JsonPropertyName("status")]
    public string? Status { get; init; }

    [JsonPropertyName("reason_code")]
    public string? ReasonCode { get; init; }

    [JsonPropertyName("amount")]
    public string? Amount { get; init; }

    [JsonPropertyName("currency")]
    public string? Currency { get; init; }

    [JsonPropertyName("payer_name")]
    public string? PayerName { get; init; }

    [JsonPropertyName("payer_email")]
    public string? PayerEmail { get; init; }

    [JsonPropertyName("note")]
    public string? Note { get; init; }

    [JsonPropertyName("transaction_subject")]
    public string? TransactionSubject { get; init; }

    [JsonPropertyName("received_at")]
    public required DateTimeOffset ReceivedAt { get; init; }

    [JsonPropertyName("outcome")]
    public required string Outcome { get; init; }

    [JsonPropertyName("reason")]
    public string? Reason { get; init; }

    [JsonPropertyName("phone_numbers")]
    public IReadOnlyList<string>? PhoneNumbers { get; init; }

    [JsonPropertyName("call_id")]
    public string? CallId { get; init; }

    [JsonPropertyName("caller_number")]
    public string? CallerNumber { get; init; }

    public string ToJson() => JsonSerializer.Serialize(this, Options);
}
