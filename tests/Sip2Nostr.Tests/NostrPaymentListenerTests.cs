using Nostr.Sdk;
using Sip2Nostr.Config;
using Sip2Nostr.Payment;
using Xunit;

namespace Sip2Nostr.Tests;

public class NostrPaymentListenerTests : IAsyncDisposable
{
    private readonly Keys _bridge = Keys.Generate();
    private readonly Keys _notifier = Keys.Generate();
    private readonly PaymentGateTests.ManualTime _time = new() { Now = DateTimeOffset.UtcNow };
    private readonly PaymentGate _gate;
    private readonly NostrPaymentListener _listener;

    public NostrPaymentListenerTests()
    {
        _gate = new PaymentGate(_time, Serilog.Core.Logger.None);
        var nostr = new NostrConfig { BridgeNsec = _bridge.SecretKey().ToBech32(), Relays = [] };
        var payment = new PaymentConfig { Enabled = true, NotifierNpub = _notifier.PublicKey().ToBech32(), MinAmount = 1.5 };
        _listener = new NostrPaymentListener(nostr, payment, _gate, _time, Serilog.Core.Logger.None);
    }

    private Task<Event> DmAsync(Keys from, string content, PublicKey? to = null) =>
        NostrSdkMethods.Nip17MakePrivateMsgAsync(from, to ?? _bridge.PublicKey(), content, null, []);

    private Task<bool> SkipsAsync() =>
        Task.FromResult(_gate.WhenSkippedAsync(new CallPipelineTests.FakeCall("4930123456").Call, CancellationToken.None).IsCompletedSuccessfully);

    [Fact]
    public async Task APaymentDmFromTheNotifierCounts()
    {
        await _listener.HandleGiftWrapAsync(await DmAsync(_notifier, PaymentMessageTests.Message()));

        Assert.True(await SkipsAsync());
    }

    [Fact]
    public async Task APaymentDmFromAnyoneElseIsIgnored()
    {
        await _listener.HandleGiftWrapAsync(await DmAsync(Keys.Generate(), PaymentMessageTests.Message()));

        Assert.False(await SkipsAsync());
    }

    [Fact]
    public async Task ADmForSomeoneElseIsIgnored()
    {
        await _listener.HandleGiftWrapAsync(await DmAsync(_notifier, PaymentMessageTests.Message(), Keys.Generate().PublicKey()));

        Assert.False(await SkipsAsync());
    }

    [Fact]
    public async Task TheSameTransactionCountsOnce()
    {
        var dm = await DmAsync(_notifier, PaymentMessageTests.Message());
        await _listener.HandleGiftWrapAsync(dm);
        await _listener.HandleGiftWrapAsync(dm);
        await _listener.HandleGiftWrapAsync(await DmAsync(_notifier, PaymentMessageTests.Message()));

        Assert.True(await SkipsAsync());
        Assert.False(await SkipsAsync());
    }

    [Fact]
    public async Task AnOldDmIsIgnored()
    {
        var dm = await DmAsync(_notifier, PaymentMessageTests.Message());
        _time.Now += NostrPaymentListener.MaxMessageAge + TimeSpan.FromMinutes(1);

        await _listener.HandleGiftWrapAsync(dm);

        Assert.False(await SkipsAsync());
    }

    [Fact]
    public async Task ADmThatIsNotAPaymentIsIgnored()
    {
        await _listener.HandleGiftWrapAsync(await DmAsync(_notifier, "hello"));

        Assert.False(await SkipsAsync());
    }

    [Fact]
    public async Task AnEventOtherThanAPrivateMessageIsIgnored()
    {
        var rumor = new EventBuilder(new Kind(1), PaymentMessageTests.Message()).FinalizeUnsigned(_notifier.PublicKey());
        var wrap = await NostrSdkMethods.Nip59MakeGiftWrapAsync(_notifier, _bridge.PublicKey(), rumor, null, []);

        await _listener.HandleGiftWrapAsync(wrap);

        Assert.False(await SkipsAsync());
    }

    [Fact]
    public async Task ADmDatedInTheFutureIsIgnored()
    {
        var dm = await DmAsync(_notifier, PaymentMessageTests.Message());
        _time.Now -= NostrPaymentListener.MaxClockSkew + TimeSpan.FromMinutes(1);

        await _listener.HandleGiftWrapAsync(dm);

        Assert.False(await SkipsAsync());
    }

    [Fact]
    public async Task ADmFromAClockSlightlyAheadCounts()
    {
        var dm = await DmAsync(_notifier, PaymentMessageTests.Message());
        _time.Now -= TimeSpan.FromMinutes(1);

        await _listener.HandleGiftWrapAsync(dm);

        Assert.True(await SkipsAsync());
    }

    [Fact]
    public async Task APaymentResentMuchLaterStillCountsOnce()
    {
        await _listener.HandleGiftWrapAsync(await DmAsync(_notifier, PaymentMessageTests.Message()));
        Assert.True(await SkipsAsync());

        _time.Now += TimeSpan.FromMinutes(30);
        var resent = new EventBuilder(new Kind(14), PaymentMessageTests.Message())
            .CustomCreatedAt(Timestamp.FromSecs((ulong)_time.Now.ToUnixTimeSeconds()))
            .FinalizeUnsigned(_notifier.PublicKey());
        await _listener.HandleGiftWrapAsync(await NostrSdkMethods.Nip59MakeGiftWrapAsync(_notifier, _bridge.PublicKey(), resent, null, []));

        Assert.False(await SkipsAsync());
    }

    public async ValueTask DisposeAsync() => await _listener.DisposeAsync();
}
