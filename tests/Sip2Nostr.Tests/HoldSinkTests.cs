using Sip2Nostr.CallerList;
using Sip2Nostr.Config;
using Sip2Nostr.Hub;
using Sip2Nostr.Shared;
using Sip2Nostr.Sinks;
using Sip2Nostr.Voicemail;
using SIPSorceryMedia.Abstractions;
using Xunit;

namespace Sip2Nostr.Tests;

public class HoldSinkTests
{
    private const string Unknown = "493000";
    private const string Whitelisted = "492000";

    private static HoldSink SinkFor(HoldConfig hold, List<SendJob> notices, CallerListConfig? callerList = null)
    {
        var gate = new CallerListGate(
            [new ConfigCallerListProvider(callerList ?? new CallerListConfig(), denyUnlisted: false, Serilog.Core.Logger.None)],
            Serilog.Core.Logger.None);
        return new HoldSink(hold, gate, notices.Add, Path.GetTempPath(), Serilog.Core.Logger.None);
    }

    [Fact]
    public async Task UnlistedCallerIsAnsweredNotifiedAndThenDeclined()
    {
        var notices = new List<SendJob>();
        var call = new FakeCall(Unknown);

        var handled = await SinkFor(new HoldConfig { DelaySeconds = 1 }, notices).TryHandleAsync(call.Call, default);

        Assert.False(handled);
        Assert.Equal(1, call.Answers);
        var notice = Assert.IsType<HoldNoticeJob>(Assert.Single(notices));
        Assert.Equal(1, notice.DelaySeconds);
    }

    [Fact]
    public async Task WhitelistedCallerIsNotHeld()
    {
        var notices = new List<SendJob>();
        var call = new FakeCall(Whitelisted);
        var list = new CallerListConfig { Whitelist = ["+492000"] };

        var handled = await SinkFor(new HoldConfig { DelaySeconds = 1 }, notices, list).TryHandleAsync(call.Call, default);

        Assert.False(handled);
        Assert.Equal(0, call.Answers);
        Assert.Empty(notices);
    }

    [Fact]
    public async Task ListedNumberIsHeldEvenWhenWhitelisted()
    {
        var notices = new List<SendJob>();
        var call = new FakeCall(Whitelisted);
        var hold = new HoldConfig { DelaySeconds = 1, Unlisted = false, Numbers = ["+492000"] };
        var list = new CallerListConfig { Whitelist = ["+492000"] };

        await SinkFor(hold, notices, list).TryHandleAsync(call.Call, default);

        Assert.Equal(1, call.Answers);
    }

    [Fact]
    public async Task UnlistedCallerIsNotHeldWhenUnlistedIsOff()
    {
        var call = new FakeCall(Unknown);

        await SinkFor(new HoldConfig { DelaySeconds = 1, Unlisted = false }, []).TryHandleAsync(call.Call, default);

        Assert.Equal(0, call.Answers);
    }

    [Fact]
    public async Task CallerHangingUpDuringTheHoldEndsTheCallWithAMissedCallNotice()
    {
        var notices = new List<SendJob>();
        var call = new FakeCall(Unknown);

        var handling = SinkFor(new HoldConfig { DelaySeconds = 30 }, notices).TryHandleAsync(call.Call, default);
        await Task.Delay(100);
        call.RemoteHangUp();

        Assert.True(await handling.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains(notices, notice => notice is MissedCallNoticeJob);
    }

    [Fact]
    public async Task ShutdownDuringTheHoldEndsItWithoutRinging()
    {
        using var cts = new CancellationTokenSource();
        var call = new FakeCall(Unknown);

        var handling = SinkFor(new HoldConfig { DelaySeconds = 30 }, []).TryHandleAsync(call.Call, cts.Token);
        await Task.Delay(100);
        cts.Cancel();

        Assert.True(await handling.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task CallerGoneBeforeAnswerGetsAMissedCallNotice()
    {
        var notices = new List<SendJob>();
        var call = new FakeCall(Unknown, answerSucceeds: false);

        var handled = await SinkFor(new HoldConfig { DelaySeconds = 1 }, notices).TryHandleAsync(call.Call, default);

        Assert.True(handled);
        Assert.IsType<MissedCallNoticeJob>(Assert.Single(notices));
    }

    [Fact]
    public async Task SoundLengthIsTheDelay()
    {
        var soundPath = Path.Combine(Path.GetTempPath(), $"sip2nostr-test-{Guid.NewGuid():N}.pcm");
        File.WriteAllBytes(soundPath, new byte[16000 * 2]);
        try
        {
            var notices = new List<SendJob>();
            var call = new FakeCall(Unknown);

            var handled = await SinkFor(new HoldConfig { Sound = soundPath }, notices).TryHandleAsync(call.Call, default)
                .WaitAsync(TimeSpan.FromSeconds(10));

            Assert.False(handled);
            Assert.Equal(2, Assert.IsType<HoldNoticeJob>(Assert.Single(notices)).DelaySeconds);
        }
        finally
        {
            File.Delete(soundPath);
        }
    }

    [Fact]
    public async Task UnusableSoundWithoutAFixedDelaySkipsTheHold()
    {
        var call = new FakeCall(Unknown);

        var handled = await SinkFor(new HoldConfig { Sound = "gone.pcm" }, []).TryHandleAsync(call.Call, default);

        Assert.False(handled);
        Assert.Equal(0, call.Answers);
    }

    [Fact]
    public void SoundFileLengthIsMeasuredAtEightKilohertzSixteenBit()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sip2nostr-test-{Guid.NewGuid():N}.pcm");
        File.WriteAllBytes(path, new byte[16000 * 5 / 2]);
        try
        {
            Assert.Equal(TimeSpan.FromSeconds(2.5), HoldDelay.OfSoundFile(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(HoldConfig.MaxDelaySeconds, true)]
    [InlineData(HoldConfig.MaxDelaySeconds + 1, false)]
    public void DelayLimitIsInclusiveOfTheMaximum(int seconds, bool expected) =>
        Assert.Equal(expected, HoldDelay.IsWithinLimit(TimeSpan.FromSeconds(seconds)));

    private sealed class FakeCall
    {
        private readonly TaskCompletionSource _hangup = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Answers { get; private set; }

        public Call Call { get; }

        public FakeCall(string number, bool answerSucceeds = true)
        {
            Call = new Call(
                "call-id",
                number,
                "line",
                new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMA),
                new SilentAudio(),
                () =>
                {
                    Answers++;
                    return Task.FromResult(answerSucceeds);
                },
                () => Task.CompletedTask,
                _hangup.Task);
        }

        public void RemoteHangUp() => _hangup.SetResult();
    }

    private sealed class SilentAudio : ICallAudio
    {
        public event Action<RtpAudioFrame>? OnAudioReceived
        {
            add { }
            remove { }
        }

        public void Send(RtpAudioFrame frame)
        {
        }

        public void SendEncodedSample(uint durationRtpUnits, byte[] sample)
        {
        }
    }
}
