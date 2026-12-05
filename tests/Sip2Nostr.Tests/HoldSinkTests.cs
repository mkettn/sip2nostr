using Sip2Nostr.CallerList;
using Sip2Nostr.Config;
using Sip2Nostr.Sinks;
using Sip2Nostr.Voicemail;
using Xunit;

namespace Sip2Nostr.Tests;

public class HoldSinkTests
{
    private static HoldSink SinkFor(HoldConfig hold, List<SendJob> notices, CallerListConfig? list = null) =>
        new(
            hold,
            new CallerListGate(
                [new ConfigCallerListProvider(list ?? new CallerListConfig(), denyUnlisted: false, Serilog.Core.Logger.None)],
                Serilog.Core.Logger.None),
            notices.Add,
            Path.GetTempPath(),
            Serilog.Core.Logger.None);

    [Fact]
    public async Task UnlistedCallerIsAnsweredNotifiedAndThenDeclined()
    {
        var notices = new List<SendJob>();
        var call = new CallHubTests.FakeCall("493000");

        var handled = await SinkFor(new HoldConfig { DelaySeconds = 1 }, notices).TryHandleAsync(call.Call, default);

        Assert.False(handled);
        Assert.Equal(1, call.Answers);
        Assert.Equal(1, Assert.IsType<HoldNoticeJob>(Assert.Single(notices)).DelaySeconds);
    }

    [Fact]
    public async Task WhitelistedCallerIsNotHeld()
    {
        var call = new CallHubTests.FakeCall("492000");
        var list = new CallerListConfig { Whitelist = ["+492000"] };

        var handled = await SinkFor(new HoldConfig { DelaySeconds = 1 }, [], list).TryHandleAsync(call.Call, default);

        Assert.False(handled);
        Assert.Equal(0, call.Answers);
    }

    [Fact]
    public async Task CallerHangingUpDuringTheHoldEndsTheCallWithAMissedCallNotice()
    {
        var notices = new List<SendJob>();
        var call = new CallHubTests.FakeCall("493000");

        var handling = SinkFor(new HoldConfig { DelaySeconds = 30 }, notices).TryHandleAsync(call.Call, default);
        await Task.Delay(100);
        call.RemoteHangUp();

        Assert.True(await handling.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains(notices, notice => notice is MissedCallNoticeJob);
    }

    [Fact]
    public async Task UnusableSoundWithoutAFixedDelaySkipsTheHold()
    {
        var call = new CallHubTests.FakeCall("493000");

        var handled = await SinkFor(new HoldConfig { Sound = "gone.pcm" }, []).TryHandleAsync(call.Call, default);

        Assert.False(handled);
        Assert.Equal(0, call.Answers);
    }
}
