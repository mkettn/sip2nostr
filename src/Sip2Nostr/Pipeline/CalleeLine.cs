namespace Sip2Nostr.Pipeline;

// The callee is one person on one NosCall device, so however many SIP
// calls are up, only one of them rings or talks to the callee at a time.
// A call keeps the line from the first stage that takes it until one of
// them releases it, so a held caller isn't overtaken between leaving hold
// and being rung.
public sealed class CalleeLine
{
    private readonly SemaphoreSlim _free = new(1, 1);
    private string? _owner;

    public async Task AcquireAsync(string callId, CancellationToken ct)
    {
        if (Volatile.Read(ref _owner) == callId)
        {
            return;
        }

        await _free.WaitAsync(ct);
        Volatile.Write(ref _owner, callId);
    }

    public void Release(string callId)
    {
        if (Interlocked.CompareExchange(ref _owner, null, callId) == callId)
        {
            _free.Release();
        }
    }
}
