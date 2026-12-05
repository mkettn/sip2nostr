using Serilog;

namespace Sip2Nostr.Hub;

// Runs each call through route (built from config in Program.cs; see
// docs/hub-architecture.md), then hangs it up whatever happened. route
// returns false when nothing took the call, which leaves it ringing until
// the caller gives up.
public sealed class CallHub(Func<Call, CancellationToken, Task<bool>> route, ILogger logger)
{
    // SipCallSource carries one call at a time, so the latest call is the
    // only one DrainAsync can have to wait for.
    private Task _current = Task.CompletedTask;

    public Task HandleAsync(Call call, CancellationToken ct) => _current = RouteAsync(call, ct);

    // Gives a call that's mid-hangup or mid-recording at shutdown up to
    // grace to finish - see docs/propagating-to-nostr.md.
    public async Task DrainAsync(TimeSpan grace)
    {
        if (_current.IsCompleted)
        {
            return;
        }

        logger.Information("Waiting up to {GraceSeconds}s for the current call to finish shutting down.", grace.TotalSeconds);
        await Task.WhenAny(_current, Task.Delay(grace));
    }

    private async Task RouteAsync(Call call, CancellationToken ct)
    {
        try
        {
            if (await route(call, ct))
            {
                return;
            }

            logger.Information(
                "No sink handled call {CallId} from {CallerNumber}; leaving it ringing until the caller hangs up.",
                call.CallId,
                call.CallerNumber);
            await call.WhenRemoteHungUp;
        }
        catch (Exception exception)
        {
            logger.Error(exception, "Unhandled exception routing call {CallId} from {CallerNumber}.", call.CallId, call.CallerNumber);
        }
        finally
        {
            await call.HangupAsync();
        }
    }
}
