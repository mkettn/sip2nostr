using Sip2Nostr.CallerList;
using Sip2Nostr.Config;
using Sip2Nostr.Sinks;
using Sip2Nostr.Voicemail;
using Xunit;

namespace Sip2Nostr.Tests;

public class HoldSinkTests
{
    private readonly List<SendJob> _notices = [];

    private Task<bool> HoldAsync(
        HoldConfig hold,
        CallHubTests.FakeCall? call = null,
        CallerListConfig? list = null,
        CancellationToken ct = default)
    {
        var gate = new CallerListGate(
            [new ConfigCallerListProvider(list ?? new CallerListConfig(), denyUnlisted: false, Serilog.Core.Logger.None)],
            Serilog.Core.Logger.None);
        var sink = new HoldSink(hold, gate, _notices.Add, Path.GetTempPath(), Serilog.Core.Logger.None);
        return sink.TryHandleAsync((call ?? new CallHubTests.FakeCall("493000")).Call, ct).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task UnlistedCallerIsAnsweredNotifiedAndThenDeclined()
    {
        var call = new CallHubTests.FakeCall("493000");

        Assert.False(await HoldAsync(new HoldConfig { DelaySeconds = 1 }, call));

        Assert.Equal(1, call.Answers);
        Assert.Equal(1, Assert.IsType<HoldNoticeJob>(Assert.Single(_notices)).DelaySeconds);
    }

    [Fact]
    public async Task WhitelistedCallerIsNotHeld()
    {
        var call = new CallHubTests.FakeCall("492000");

        Assert.False(await HoldAsync(new HoldConfig { DelaySeconds = 1 }, call, new CallerListConfig { Whitelist = ["+492000"] }));

        Assert.Equal(0, call.Answers);
    }

    [Fact]
    public async Task CallerHangingUpDuringTheHoldEndsTheCallWithAMissedCallNotice()
    {
        var call = new CallHubTests.FakeCall("493000");

        var holding = HoldAsync(new HoldConfig { DelaySeconds = 30 }, call);
        await Task.Delay(100);
        call.RemoteHangUp();

        Assert.True(await holding);
        Assert.Contains(_notices, notice => notice is MissedCallNoticeJob);
    }

    [Fact]
    public async Task ShutdownDuringTheHoldEndsItWithoutRinging()
    {
        using var cts = new CancellationTokenSource();

        var holding = HoldAsync(new HoldConfig { DelaySeconds = 30 }, ct: cts.Token);
        await Task.Delay(100);
        cts.Cancel();

        Assert.True(await holding);
    }

    [Fact]
    public async Task AnswerFailureDeclinesWithoutNotifying()
    {
        Assert.False(await HoldAsync(new HoldConfig { DelaySeconds = 1 }, new CallHubTests.FakeCall("493000", answers: false)));

        Assert.Empty(_notices);
    }

    [Fact]
    public async Task UnusableSoundWithoutAFixedDelaySkipsTheHold()
    {
        var call = new CallHubTests.FakeCall("493000");

        Assert.False(await HoldAsync(new HoldConfig { Sound = "gone.pcm" }, call));

        Assert.Equal(0, call.Answers);
    }

    [Fact]
    public async Task SoundLengthIsTheDelay()
    {
        var soundPath = Path.Combine(Path.GetTempPath(), $"sip2nostr-test-{Guid.NewGuid():N}.pcm");
        File.WriteAllBytes(soundPath, new byte[16000 * 2]);
        try
        {
            Assert.False(await HoldAsync(new HoldConfig { Sound = soundPath }));

            Assert.Equal(2, Assert.IsType<HoldNoticeJob>(Assert.Single(_notices)).DelaySeconds);
        }
        finally
        {
            File.Delete(soundPath);
        }
    }
}
