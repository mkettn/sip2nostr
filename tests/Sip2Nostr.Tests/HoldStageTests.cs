using Serilog.Core;
using Serilog.Events;
using Sip2Nostr.CallerList;
using Sip2Nostr.Config;
using Sip2Nostr.Pipeline;
using Sip2Nostr.Stages;
using Sip2Nostr.Voicemail;
using Xunit;

namespace Sip2Nostr.Tests;

public class HoldStageTests
{
    private readonly List<SendJob> _notices = [];
    private readonly CalleeLine _line = new();
    private readonly WaitingForLineSink _waitingForLine = new();

    private Task<StageResult> HoldAsync(
        HoldConfig hold,
        CallPipelineTests.FakeCall? call = null,
        CallerListConfig? list = null,
        CancellationToken ct = default,
        IHoldSkip? skip = null)
    {
        var gate = new CallerListGate(
            [new ConfigCallerListProvider(list ?? new CallerListConfig(), denyUnlisted: false, Serilog.Core.Logger.None)],
            Serilog.Core.Logger.None);
        var logger = new Serilog.LoggerConfiguration().WriteTo.Sink(_waitingForLine).CreateLogger();
        var stage = new HoldStage(hold, gate, _line, skip, _notices.Add, Path.GetTempPath(), logger);
        return stage.RunAsync((call ?? new CallPipelineTests.FakeCall("493000")).Call, ct).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task UnlistedCallerIsAnsweredNotifiedAndThenPassedOn()
    {
        var call = new CallPipelineTests.FakeCall("493000");

        Assert.Equal(StageResult.Continue, await HoldAsync(new HoldConfig { DelaySeconds = 1 }, call));

        Assert.Equal(1, call.Answers);
        Assert.Equal(1, Assert.IsType<HoldNoticeJob>(Assert.Single(_notices)).DelaySeconds);
    }

    [Fact]
    public async Task WhitelistedCallerIsNotHeld()
    {
        var call = new CallPipelineTests.FakeCall("492000");

        Assert.Equal(StageResult.Continue, await HoldAsync(new HoldConfig { DelaySeconds = 1 }, call, new CallerListConfig { Whitelist = ["+492000"] }));

        Assert.Equal(0, call.Answers);
    }

    [Fact]
    public async Task CallerHangingUpDuringTheHoldEndsTheCallWithAMissedCallNotice()
    {
        var call = new CallPipelineTests.FakeCall("493000");

        var holding = HoldAsync(new HoldConfig { DelaySeconds = 30 }, call);
        await Task.Delay(100);
        call.RemoteHangUp();

        Assert.Equal(StageResult.Done, await holding);
        Assert.Contains(_notices, notice => notice is MissedCallNoticeJob);
    }

    [Fact]
    public async Task ShutdownDuringTheHoldEndsItWithoutRinging()
    {
        using var cts = new CancellationTokenSource();

        var holding = HoldAsync(new HoldConfig { DelaySeconds = 30 }, ct: cts.Token);
        await Task.Delay(100);
        cts.Cancel();

        Assert.Equal(StageResult.Done, await holding);
    }

    [Fact]
    public async Task AnswerFailureContinuesWithoutNotifying()
    {
        Assert.Equal(StageResult.Continue, await HoldAsync(new HoldConfig { DelaySeconds = 1 }, new CallPipelineTests.FakeCall("493000", answers: false)));

        Assert.Empty(_notices);
    }

    [Fact]
    public async Task UnusableSoundWithoutAFixedDelaySkipsTheHold()
    {
        var call = new CallPipelineTests.FakeCall("493000");

        Assert.Equal(StageResult.Continue, await HoldAsync(new HoldConfig { Sound = "gone.pcm" }, call));

        Assert.Equal(0, call.Answers);
    }

    [Fact]
    public async Task SoundLengthIsTheDelay()
    {
        var soundPath = Path.Combine(Path.GetTempPath(), $"sip2nostr-test-{Guid.NewGuid():N}.pcm");
        File.WriteAllBytes(soundPath, new byte[16000 * 2]);
        try
        {
            Assert.Equal(StageResult.Continue, await HoldAsync(new HoldConfig { Sound = soundPath }));

            Assert.Equal(2, Assert.IsType<HoldNoticeJob>(Assert.Single(_notices)).DelaySeconds);
        }
        finally
        {
            File.Delete(soundPath);
        }
    }

    [Fact]
    public async Task BusyCalleeKeepsTheCallerOnHoldUntilTheLineIsFree()
    {
        await _line.AcquireAsync("other-call", CancellationToken.None);
        var call = new CallPipelineTests.FakeCall("493000");

        var holding = HoldAsync(new HoldConfig { DelaySeconds = 1 }, call);
        await _waitingForLine.Reached.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(holding.IsCompleted);

        _line.Release("other-call");

        Assert.Equal(StageResult.Continue, await holding);
        Assert.True(_line.AcquireAsync(call.Call.CallId, CancellationToken.None).IsCompletedSuccessfully);
    }

    [Fact]
    public async Task CallerHangingUpWhileWaitingForTheLineLeavesItWithTheOtherCall()
    {
        await _line.AcquireAsync("other-call", CancellationToken.None);
        var call = new CallPipelineTests.FakeCall("493000");

        var holding = HoldAsync(new HoldConfig { DelaySeconds = 1 }, call);
        await _waitingForLine.Reached.WaitAsync(TimeSpan.FromSeconds(5));
        call.RemoteHangUp();

        Assert.Equal(StageResult.Done, await holding);
        var next = _line.AcquireAsync("next-call", CancellationToken.None);
        Assert.False(next.IsCompleted);
        _line.Release("other-call");
        await next.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task SkippingEndsTheHoldEarly()
    {
        var skip = new FakeSkip();
        var call = new CallPipelineTests.FakeCall("493000");

        var holding = HoldAsync(new HoldConfig { DelaySeconds = 120 }, call, skip: skip);
        await skip.Asked.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(holding.IsCompleted);
        skip.Skip();

        Assert.Equal(StageResult.Continue, await holding);
        Assert.Equal(1, call.Answers);
    }

    [Fact]
    public async Task ASkippedHoldStillWaitsForABusyCallee()
    {
        await _line.AcquireAsync("other-call", CancellationToken.None);
        var skip = new FakeSkip();
        var call = new CallPipelineTests.FakeCall("493000");

        var holding = HoldAsync(new HoldConfig { DelaySeconds = 120 }, call, skip: skip);
        await skip.Asked.WaitAsync(TimeSpan.FromSeconds(5));
        skip.Skip();
        await _waitingForLine.Reached.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(holding.IsCompleted);

        _line.Release("other-call");

        Assert.Equal(StageResult.Continue, await holding);
    }

    [Fact]
    public async Task TheSkipIsCancelledOnceTheHoldEndsAnyway()
    {
        var skip = new FakeSkip();
        var call = new CallPipelineTests.FakeCall("493000");

        var holding = HoldAsync(new HoldConfig { DelaySeconds = 120 }, call, skip: skip);
        await skip.Asked.WaitAsync(TimeSpan.FromSeconds(5));
        call.RemoteHangUp();

        Assert.Equal(StageResult.Done, await holding);
        Assert.True(skip.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task TheSkipIsCancelledOnceTheDelayIsOverEvenIfTheCalleeIsBusy()
    {
        await _line.AcquireAsync("other-call", CancellationToken.None);
        var skip = new FakeSkip();
        var call = new CallPipelineTests.FakeCall("493000");

        var holding = HoldAsync(new HoldConfig { DelaySeconds = 1 }, call, skip: skip);
        await _waitingForLine.Reached.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(skip.Token.IsCancellationRequested);
        call.RemoteHangUp();
        Assert.Equal(StageResult.Done, await holding);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailingSkipHoldsForTheFullDelay(bool cancelledOnItsOwn)
    {
        var skip = new FakeSkip();
        var call = new CallPipelineTests.FakeCall("493000");

        var holding = HoldAsync(new HoldConfig { DelaySeconds = 120 }, call, skip: skip);
        await skip.Asked.WaitAsync(TimeSpan.FromSeconds(5));
        if (cancelledOnItsOwn)
        {
            skip.CancelOnItsOwn();
        }
        else
        {
            skip.Fail();
        }

        await Task.Delay(300);
        Assert.False(holding.IsCompleted);
        call.RemoteHangUp();
        Assert.Equal(StageResult.Done, await holding);
    }

    private sealed class FakeSkip : IHoldSkip
    {
        private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _skip = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Asked => _asked.Task;

        public CancellationToken Token { get; private set; }

        public void Skip() => _skip.SetResult();

        public void Fail() => _skip.SetException(new InvalidOperationException("payment check down"));

        public void CancelOnItsOwn() => _skip.SetCanceled();

        public Task WhenSkippedAsync(Call call, CancellationToken ct)
        {
            Token = ct;
            _asked.SetResult();
            return _skip.Task.WaitAsync(ct);
        }
    }

    private sealed class WaitingForLineSink : ILogEventSink
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => _reached.Task;

        public void Emit(LogEvent logEvent)
        {
            if (logEvent.MessageTemplate.Text.StartsWith("Callee is on another call", StringComparison.Ordinal))
            {
                _reached.TrySetResult();
            }
        }
    }
}
