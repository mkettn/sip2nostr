using Sip2Nostr.Config;
using Sip2Nostr.Payment;
using Xunit;

namespace Sip2Nostr.Tests;

public class PaymentMessageTests
{
    private static readonly PaymentConfig Payment = new() { Enabled = true, NotifierNpub = "npub", MinAmount = 1.5 };

    internal static string Message(string amount = "\"1.50\"", string note = "+49 30 123456", string currency = "EUR", string type = "payment_received", string transactionId = "61E67681CH3238416") =>
        $$"""{"type":"{{type}}","provider":"paypal","transaction_id":"{{transactionId}}","amount":{{amount}},"currency":"{{currency}}","note":"{{note}}","payer_name":"Jane Doe"}""";

    [Theory]
    [InlineData("Please put me through: +49 30 123456", "4930123456")]
    [InlineData("030/123456 thanks", "030123456")]
    [InlineData("0049 (30) 123-456", "4930123456")]
    [InlineData("+49 (0)30 123456", "4930123456")]
    [InlineData("ref 20261207, call me: 030 123456", "20261207,030123456")]
    [InlineData("for 2 minutes", "")]
    [InlineData("", "")]
    public void TheNumbersAreTakenFromTheNote(string note, string numbers) =>
        Assert.Equal(numbers, string.Join(',', PaymentMessage.NumbersInNote(note)));

    [Theory]
    [InlineData("\"1.50\"")]
    [InlineData("2")]
    [InlineData("\"10.00\"")]
    public void APaymentWithANumberCounts(string amount)
    {
        Assert.Equal(["4930123456"], PaymentMessage.PaidNumbers(Message(amount), Payment, out var transactionId, out _)!);
        Assert.Equal("61E67681CH3238416", transactionId);
    }

    [Theory]
    [InlineData("not json", "isn't JSON")]
    [InlineData("[]", "isn't a \"payment_received\" message")]
    [InlineData("{\"type\":\"refund\"}", "isn't a \"payment_received\" message")]
    public void AMessageThatIsNotAPaymentIsRefused(string content, string reason)
    {
        Assert.Null(PaymentMessage.PaidNumbers(content, Payment, out _, out var why));
        Assert.Contains(reason, why);
    }

    [Fact]
    public void APaymentWithoutATransactionIdIsRefused()
    {
        Assert.Null(PaymentMessage.PaidNumbers(Message(transactionId: ""), Payment, out _, out var why));
        Assert.Contains("transaction_id", why);
    }

    [Fact]
    public void APaymentInAnotherCurrencyIsRefused()
    {
        Assert.Null(PaymentMessage.PaidNumbers(Message(currency: "USD"), Payment, out _, out var why));
        Assert.Contains("USD", why);
    }

    [Theory]
    [InlineData("\"1.49\"")]
    [InlineData("\"-2.00\"")]
    [InlineData("\"1,50\"")]
    [InlineData("null")]
    [InlineData("1.49")]
    public void APaymentBelowTheMinimumOrWithoutAnAmountIsRefused(string amount)
    {
        Assert.Null(PaymentMessage.PaidNumbers(Message(amount), Payment, out _, out var why));
        Assert.Contains("less than", why);
    }

    [Fact]
    public void APaymentWithoutANumberInItsNoteIsRefused()
    {
        Assert.Null(PaymentMessage.PaidNumbers(Message(note: "thanks"), Payment, out _, out var why));
        Assert.Contains("no phone number", why);
    }
}
