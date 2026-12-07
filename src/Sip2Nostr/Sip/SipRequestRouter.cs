using SIPSorcery.SIP;

namespace Sip2Nostr.Sip;

public enum RequestRoute
{
    NewCall,
    LeaveToCall,
    Ignore,
    LoopDetected,
    CallDoesNotExist,
    MethodNotAllowed,
    NotImplemented,
}

public sealed record ActiveCall(string InviteCallId, string? DialogueCallId);

// Per-call SIPUserAgents share the transport non-exclusively, and in that
// mode a SIPUserAgent stays silent about every request it doesn't
// implement. Left unanswered, an in-dialogue UPDATE (a session-timer
// refresh) times out and the provider tears the call down, so every
// request no call's user agent answers gets its response from here.
public static class SipRequestRouter
{
    public const string Allow = "INVITE, ACK, CANCEL, BYE, OPTIONS";

    // What SIPUserAgent.DialogRequestReceivedAsync answers in an established
    // dialogue (SIPSorcery 10.0.17).
    private static readonly HashSet<SIPMethodsEnum> DialogueMethods =
    [
        SIPMethodsEnum.BYE,
        SIPMethodsEnum.INVITE,
        SIPMethodsEnum.OPTIONS,
        SIPMethodsEnum.MESSAGE,
        SIPMethodsEnum.REFER,
        SIPMethodsEnum.NOTIFY,
    ];

    public static RequestRoute Route(SIPRequest request, IReadOnlyCollection<ActiveCall> calls)
    {
        var method = request.Method;
        var callId = request.Header.CallId;
        var inDialogue = request.Header.To?.ToTag is not null;

        if (method == SIPMethodsEnum.ACK)
        {
            return RequestRoute.Ignore;
        }

        if (inDialogue && request.Header.From?.FromTag is not null && calls.Any(call => call.DialogueCallId == callId))
        {
            return DialogueMethods.Contains(method) ? RequestRoute.LeaveToCall : RequestRoute.NotImplemented;
        }

        if (method == SIPMethodsEnum.INVITE)
        {
            if (inDialogue)
            {
                return RequestRoute.CallDoesNotExist;
            }

            // A Replaces INVITE for an answered call is that call's attended
            // transfer, which its own user agent takes.
            var replaces = request.Header.Replaces;
            if (!string.IsNullOrWhiteSpace(replaces) &&
                calls.Any(call => call.DialogueCallId == replaces.Split(';')[0].Trim()))
            {
                return RequestRoute.LeaveToCall;
            }

            return calls.Any(call => call.InviteCallId == callId) ? RequestRoute.LoopDetected : RequestRoute.NewCall;
        }

        // A CANCEL that matches a ringing call is answered by the transport
        // before it gets here.
        if (method == SIPMethodsEnum.CANCEL)
        {
            return RequestRoute.CallDoesNotExist;
        }

        // Includes a BYE that crosses ours: the user agent drops its
        // dialogue the moment it hangs up, before the call is gone from the
        // list.
        if (method == SIPMethodsEnum.BYE)
        {
            return RequestRoute.CallDoesNotExist;
        }

        // A ringing call's early dialogue, e.g. an UPDATE before the answer.
        if (calls.Any(call => call.InviteCallId == callId))
        {
            return RequestRoute.MethodNotAllowed;
        }

        return inDialogue ? RequestRoute.CallDoesNotExist : RequestRoute.MethodNotAllowed;
    }
}
