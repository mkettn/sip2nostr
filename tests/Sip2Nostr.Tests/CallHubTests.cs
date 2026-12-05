using Serilog;
using SIPSorceryMedia.Abstractions;
using Sip2Nostr.Hub;
using Xunit;

namespace Sip2Nostr.Tests;

public class CallHubTests
{
    [Fact]
    public async Task NeverAnswersACallItself()
    {
        var call = new FakeCall();

        await RouteAsync(call, (_, _) => Task.FromResult(true));

        Assert.Equal(0, call.Answers);
        Assert.Equal(1, call.Hangups);
    }

    [Fact]
    public async Task LeavesAnUnhandledCallUpUntilTheCallerHangsUp()
    {
        var call = new FakeCall();

        var routing = RouteAsync(call, (_, _) => Task.FromResult(false));

        Assert.False(routing.IsCompleted);
        call.RemoteHangUp();
        await routing;
        Assert.Equal(1, call.Hangups);
    }

    [Fact]
    public async Task HangsUpAfterTheRouteThrows()
    {
        var call = new FakeCall();

        await RouteAsync(call, (_, _) => throw new InvalidOperationException("boom"));

        Assert.Equal(1, call.Hangups);
    }

    [Fact]
    public async Task DrainAsyncReturnsImmediatelyWhenNothingIsInFlight()
    {
        var hub = new CallHub((_, _) => Task.FromResult(true), new LoggerConfiguration().CreateLogger());

        var drain = hub.DrainAsync(TimeSpan.FromSeconds(5));

        Assert.True(drain.IsCompleted);
        await drain;
    }

    [Fact]
    public async Task DrainAsyncWaitsForAnInFlightCallToFinish()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = new FakeCall();
        var hub = new CallHub(Gated(gate.Task), new LoggerConfiguration().CreateLogger());

        var routing = hub.HandleAsync(call.Call, CancellationToken.None);
        var drain = hub.DrainAsync(TimeSpan.FromSeconds(5));

        Assert.False(drain.IsCompleted);
        gate.SetResult();
        await drain;
        await routing;
    }

    [Fact]
    public async Task DrainAsyncGivesUpAfterTheGracePeriod()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = new FakeCall();
        var hub = new CallHub(Gated(gate.Task), new LoggerConfiguration().CreateLogger());

        var routing = hub.HandleAsync(call.Call, CancellationToken.None);
        await hub.DrainAsync(TimeSpan.FromMilliseconds(20));

        // DrainAsync gave up on its own grace period; the call underneath
        // is still running regardless.
        Assert.False(routing.IsCompleted);
        gate.SetResult();
        await routing;
    }

    private static Task RouteAsync(FakeCall call, Func<Call, CancellationToken, Task<bool>> route) =>
        new CallHub(route, new LoggerConfiguration().CreateLogger()).HandleAsync(call.Call, CancellationToken.None);

    private static Func<Call, CancellationToken, Task<bool>> Gated(Task gate) => async (_, _) =>
    {
        await gate;
        return true;
    };

    internal sealed class FakeCall
    {
        private readonly TaskCompletionSource _hangupTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Answers { get; private set; }

        public int Hangups { get; private set; }

        public Call Call { get; }

        public FakeCall(string number = "+4900000000", bool answers = true)
        {
            Call = new Call(
                "call-id",
                number,
                new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMA),
                new FakeAudio(),
                () =>
                {
                    Answers++;
                    return Task.FromResult(answers);
                },
                () =>
                {
                    Hangups++;
                    return Task.CompletedTask;
                },
                _hangupTcs.Task);
        }

        public void RemoteHangUp() => _hangupTcs.SetResult();
    }

    private sealed class FakeAudio : ICallAudio
    {
        public event Action<RtpAudioFrame>? OnAudioReceived;

        public void Send(RtpAudioFrame frame) => OnAudioReceived?.Invoke(frame);

        public void SendEncodedSample(uint durationRtpUnits, byte[] sample)
        {
        }
    }
}
