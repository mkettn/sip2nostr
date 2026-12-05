using Sip2Nostr.Config;
using Sip2Nostr.Pipeline;
using Sip2Nostr.Stages;
using Xunit;

namespace Sip2Nostr.Tests;

public class CalleeLineTests
{
    private readonly CalleeLine _line = new();

    [Fact]
    public async Task SecondCallWaitsUntilTheFirstReleases()
    {
        await _line.AcquireAsync("a", CancellationToken.None);

        var b = _line.AcquireAsync("b", CancellationToken.None);
        Assert.False(b.IsCompleted);

        _line.Release("a");
        await b.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task OwnerAcquiringAgainDoesNotWait()
    {
        await _line.AcquireAsync("a", CancellationToken.None);

        Assert.True(_line.AcquireAsync("a", CancellationToken.None).IsCompletedSuccessfully);
    }

    [Fact]
    public async Task ReleaseByANonOwnerIsIgnored()
    {
        await _line.AcquireAsync("a", CancellationToken.None);
        _line.Release("b");

        Assert.False(_line.AcquireAsync("c", CancellationToken.None).IsCompleted);
    }

    [Fact]
    public async Task BusyCalleeWithARingTimeoutContinuesToVoicemail()
    {
        await _line.AcquireAsync("other-call", CancellationToken.None);
        var call = new CallPipelineTests.FakeCall("493000");

        var result = await NosCall(ringTimeoutSeconds: 1).RunAsync(call.Call, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(StageResult.Continue, result);
        Assert.Equal(0, call.Answers);
    }

    [Fact]
    public async Task CallerHangingUpWhileTheCalleeIsBusyEndsTheCall()
    {
        await _line.AcquireAsync("other-call", CancellationToken.None);
        var call = new CallPipelineTests.FakeCall("493000");

        var ringing = NosCall(ringTimeoutSeconds: null).RunAsync(call.Call, CancellationToken.None);
        await Task.Delay(100);
        call.RemoteHangUp();

        Assert.Equal(StageResult.Done, await ringing.WaitAsync(TimeSpan.FromSeconds(5)));
        _line.Release("other-call");
        await _line.AcquireAsync("next-call", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1));
    }

    private NosCallStage NosCall(int? ringTimeoutSeconds) =>
        new(new NostrConfig(), new WebRtcConfig(), ringTimeoutSeconds, _line, Serilog.Core.Logger.None);
}
