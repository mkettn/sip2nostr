using Sip2Nostr.Payment;
using Xunit;

namespace Sip2Nostr.Tests;

public class PaymentGateTests
{
    private readonly ManualTime _time = new();
    private readonly PaymentGate _gate;

    public PaymentGateTests() => _gate = new PaymentGate(_time, Serilog.Core.Logger.None);

    [Theory]
    [InlineData("4930123456", "4930123456", true)]
    [InlineData("4930123456", "030123456", true)]
    [InlineData("4930123456", "30123456", true)]
    [InlineData("4930123456", "3456", false)]
    [InlineData("4930123456", "030123457", false)]
    [InlineData("030123456", "4930123456", true)]
    [InlineData("", "4930123456", false)]
    public void ANotedNumberMatchesTheCallerIdItEndsWith(string callerNumber, string paidNumber, bool matches) =>
        Assert.Equal(matches, PaymentGate.Matches(callerNumber, paidNumber));

    [Fact]
    public async Task APaymentDuringTheHoldSkipsIt()
    {
        var call = new CallPipelineTests.FakeCall("4930123456");
        var skipped = _gate.WhenSkippedAsync(call.Call, CancellationToken.None);
        Assert.False(skipped.IsCompleted);

        _gate.RecordPayment(["030123456"]);

        await skipped.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void APaymentForSomeoneElseLeavesTheHoldAlone()
    {
        var skipped = _gate.WhenSkippedAsync(new CallPipelineTests.FakeCall("4930123456").Call, CancellationToken.None);

        _gate.RecordPayment(["4940999999"]);

        Assert.False(skipped.IsCompleted);
    }

    [Fact]
    public void APaymentBeforeTheHoldSkipsTheNextOneOnly()
    {
        _gate.RecordPayment(["4930123456"]);

        Assert.True(_gate.WhenSkippedAsync(new CallPipelineTests.FakeCall("4930123456").Call, CancellationToken.None).IsCompletedSuccessfully);
        Assert.False(_gate.WhenSkippedAsync(new CallPipelineTests.FakeCall("4930123456").Call, CancellationToken.None).IsCompleted);
    }

    [Fact]
    public void AnUnclaimedPaymentExpires()
    {
        _gate.RecordPayment(["4930123456"]);
        _time.Now += PaymentGate.UnclaimedLifetime + TimeSpan.FromSeconds(1);

        Assert.False(_gate.WhenSkippedAsync(new CallPipelineTests.FakeCall("4930123456").Call, CancellationToken.None).IsCompleted);
    }

    [Fact]
    public void APaymentAfterTheHoldEndedIsKeptForTheNextCall()
    {
        using var hold = new CancellationTokenSource();
        var skipped = _gate.WhenSkippedAsync(new CallPipelineTests.FakeCall("4930123456").Call, hold.Token);
        hold.Cancel();
        Assert.True(skipped.IsCanceled);

        _gate.RecordPayment(["4930123456"]);

        Assert.True(_gate.WhenSkippedAsync(new CallPipelineTests.FakeCall("4930123456").Call, CancellationToken.None).IsCompletedSuccessfully);
    }

    internal sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
