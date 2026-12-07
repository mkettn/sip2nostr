using Serilog;
using SIPSorceryMedia.Abstractions;
using Sip2Nostr.Config;
using Sip2Nostr.Pipeline;
using Sip2Nostr.Stages;
using Sip2Nostr.Voicemail;
using Xunit;

namespace Sip2Nostr.Tests;

public class CallPipelineTests
{
    [Fact]
    public async Task RunsStagesInOrderUntilOneIsDone()
    {
        var continuing = new FakeStage(StageResult.Continue);
        var done = new FakeStage(StageResult.Done);
        var never = new FakeStage(StageResult.Done);

        await RunAsync(new FakeCall(), continuing, done, never);

        Assert.Equal(1, continuing.Runs);
        Assert.Equal(1, done.Runs);
        Assert.Equal(0, never.Runs);
    }

    [Fact]
    public async Task NeverAnswersACallItself()
    {
        var call = new FakeCall();

        await RunAsync(call, new FakeStage(StageResult.Continue), new FakeStage(StageResult.Done));

        Assert.Equal(0, call.Answers);
        Assert.Equal(1, call.Hangups);
    }

    [Fact]
    public async Task LeavesACallNoStageTookRingingUntilTheCallerHangsUp()
    {
        var call = new FakeCall();

        var running = RunAsync(call, new FakeStage(StageResult.Continue));

        Assert.False(running.IsCompleted);
        call.RemoteHangUp();
        await running;
        Assert.Equal(1, call.Hangups);
    }

    [Fact]
    public async Task HangsUpAfterAStageThrows()
    {
        var call = new FakeCall();

        await RunAsync(call, new ThrowingStage());

        Assert.Equal(1, call.Hangups);
    }

    [Fact]
    public async Task DrainAsyncReturnsImmediatelyWhenNothingIsInFlight()
    {
        var pipeline = new CallPipeline([], new LoggerConfiguration().CreateLogger());

        var drain = pipeline.DrainAsync(TimeSpan.FromSeconds(5));

        Assert.True(drain.IsCompleted);
        await drain;
    }

    [Fact]
    public async Task DrainAsyncWaitsForAnInFlightCallToFinish()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipeline = new CallPipeline([new GatedStage(gate.Task)], new LoggerConfiguration().CreateLogger());

        var running = pipeline.HandleAsync(new FakeCall().Call, CancellationToken.None);
        var drain = pipeline.DrainAsync(TimeSpan.FromSeconds(5));

        Assert.False(drain.IsCompleted);
        gate.SetResult();
        await drain;
        await running;
    }

    [Fact]
    public async Task DrainAsyncGivesUpAfterTheGracePeriod()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipeline = new CallPipeline([new GatedStage(gate.Task)], new LoggerConfiguration().CreateLogger());

        var running = pipeline.HandleAsync(new FakeCall().Call, CancellationToken.None);
        await pipeline.DrainAsync(TimeSpan.FromMilliseconds(20));

        // DrainAsync gave up on its own grace period; the call underneath
        // is still running regardless.
        Assert.False(running.IsCompleted);
        gate.SetResult();
        await running;
    }

    [Fact]
    public async Task DrainAsyncWaitsForEveryInFlightCall()
    {
        var gates = new Dictionary<string, TaskCompletionSource>
        {
            ["a"] = new(),
            ["b"] = new(),
        };
        var pipeline = new CallPipeline([new PerCallGatedStage(gates)], new LoggerConfiguration().CreateLogger());
        var a = pipeline.HandleAsync(new FakeCall(callId: "a").Call, CancellationToken.None);
        var b = pipeline.HandleAsync(new FakeCall(callId: "b").Call, CancellationToken.None);

        var drain = pipeline.DrainAsync(TimeSpan.FromSeconds(5));
        gates["a"].SetResult();
        await a;
        Assert.False(drain.IsCompleted);

        gates["b"].SetResult();
        await drain.WaitAsync(TimeSpan.FromSeconds(5));
        await b;
    }

    [Fact]
    public async Task AStageThatThrowsWhileHoldingTheCalleeLineStillFreesIt()
    {
        var line = new CalleeLine();
        var pipeline = new CallPipeline([new LineTakingThrowingStage(line)], new LoggerConfiguration().CreateLogger(), line);

        await pipeline.HandleAsync(new FakeCall(callId: "a").Call, CancellationToken.None);

        await line.AcquireAsync("b", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData(false, true, true, new[] { typeof(LocalTestAudioStage) })]
    [InlineData(true, false, false, new[] { typeof(NosCallStage) })]
    [InlineData(true, true, false, new[] { typeof(HoldStage), typeof(NosCallStage) })]
    [InlineData(true, false, true, new[] { typeof(NosCallStage), typeof(VoicemailStage) })]
    [InlineData(true, true, true, new[] { typeof(HoldStage), typeof(NosCallStage), typeof(VoicemailStage) })]
    public async Task BuildOrdersTheStagesFromConfig(bool nostr, bool hold, bool voicemail, Type[] expected)
    {
        var config = new AppConfig
        {
            Sip = new SipConfig { ProviderHost = "sip.example.com", Username = "user", Password = "pass" },
            Nostr = new NostrConfig { Enabled = nostr },
            Hold = new HoldConfig { Enabled = hold },
            Voicemail = new VoicemailConfig { Enabled = voicemail },
        };
        var logger = new LoggerConfiguration().CreateLogger();
        await using var sender = new VoicemailSender(config.Nostr, config.Voicemail, new FileDeliveryBackend(), logger);

        var pipeline = CallPipeline.Build(config, sender, deliveryRequiresPcm: false, holdSkip: null, logger);

        Assert.Equal(expected, pipeline.Stages.Select(stage => stage.GetType()));
    }

    private static Task RunAsync(FakeCall call, params ICallStage[] stages) =>
        new CallPipeline(stages, new LoggerConfiguration().CreateLogger()).HandleAsync(call.Call, CancellationToken.None);

    private sealed class FakeStage(StageResult result) : ICallStage
    {
        public int Runs { get; private set; }

        public Task<StageResult> RunAsync(Call call, CancellationToken ct)
        {
            Runs++;
            return Task.FromResult(result);
        }
    }

    private sealed class ThrowingStage : ICallStage
    {
        public Task<StageResult> RunAsync(Call call, CancellationToken ct) =>
            throw new InvalidOperationException("stage failed");
    }

    private sealed class GatedStage(Task gate) : ICallStage
    {
        public async Task<StageResult> RunAsync(Call call, CancellationToken ct)
        {
            await gate;
            return StageResult.Done;
        }
    }

    private sealed class LineTakingThrowingStage(CalleeLine line) : ICallStage
    {
        public async Task<StageResult> RunAsync(Call call, CancellationToken ct)
        {
            await line.AcquireAsync(call.CallId, ct);
            throw new InvalidOperationException("stage failed");
        }
    }

    private sealed class PerCallGatedStage(Dictionary<string, TaskCompletionSource> gates) : ICallStage
    {
        public async Task<StageResult> RunAsync(Call call, CancellationToken ct)
        {
            await gates[call.CallId].Task;
            return StageResult.Done;
        }
    }

    internal sealed class FakeCall
    {
        private readonly TaskCompletionSource _hangupTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Answers { get; private set; }

        public int Hangups { get; private set; }

        public Call Call { get; }

        public FakeCall(string number = "+4900000000", bool answers = true, string callId = "call-id")
        {
            Call = new Call(
                callId,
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
