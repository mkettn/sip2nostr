using SIPSorcery.SIP;
using Sip2Nostr.Sip;
using Xunit;

namespace Sip2Nostr.Tests;

public class SipRequestRouterTests
{
    private static readonly ActiveCall Ringing = new("ringing", null);
    private static readonly ActiveCall Answered = new("answered", "answered");

    private static SIPRequest Request(SIPMethodsEnum method, string callId, bool inDialogue = false, string? replaces = null)
    {
        var request = SIPRequest.GetRequest(method, SIPURI.ParseSIPURI("sip:line@sip2nostr.test"));
        request.Header.CallId = callId;
        request.Header.From.FromTag = "from-tag";
        request.Header.To.ToTag = inDialogue ? "to-tag" : null;
        request.Header.Replaces = replaces;
        return request;
    }

    private static RequestRoute Route(SIPRequest request) => SipRequestRouter.Route(request, [Ringing, Answered]);

    [Fact]
    public void NewInviteStartsACall() =>
        Assert.Equal(RequestRoute.NewCall, Route(Request(SIPMethodsEnum.INVITE, "new")));

    [Fact]
    public void SecondInviteWithAnActiveCallIdIsALoop() =>
        Assert.Equal(RequestRoute.LoopDetected, Route(Request(SIPMethodsEnum.INVITE, "ringing")));

    [Theory]
    [InlineData(SIPMethodsEnum.BYE)]
    [InlineData(SIPMethodsEnum.INVITE)]
    [InlineData(SIPMethodsEnum.OPTIONS)]
    [InlineData(SIPMethodsEnum.NOTIFY)]
    public void InDialogueRequestsTheUserAgentAnswersAreLeftToIt(SIPMethodsEnum method) =>
        Assert.Equal(RequestRoute.LeaveToCall, Route(Request(method, "answered", inDialogue: true)));

    [Theory]
    [InlineData(SIPMethodsEnum.UPDATE)]
    [InlineData(SIPMethodsEnum.INFO)]
    public void InDialogueRequestsTheUserAgentIgnoresGet501(SIPMethodsEnum method) =>
        Assert.Equal(RequestRoute.NotImplemented, Route(Request(method, "answered", inDialogue: true)));

    [Fact]
    public void EarlyDialogueRequestToARingingCallGets405() =>
        Assert.Equal(RequestRoute.MethodNotAllowed, Route(Request(SIPMethodsEnum.UPDATE, "ringing", inDialogue: true)));

    [Theory]
    [InlineData(SIPMethodsEnum.BYE, false)]
    [InlineData(SIPMethodsEnum.CANCEL, false)]
    [InlineData(SIPMethodsEnum.INVITE, true)]
    [InlineData(SIPMethodsEnum.INFO, true)]
    public void RequestsForNoCallGet481(SIPMethodsEnum method, bool inDialogue) =>
        Assert.Equal(RequestRoute.CallDoesNotExist, Route(Request(method, "gone", inDialogue)));

    [Fact]
    public void ByeCrossingOursGets481() =>
        Assert.Equal(RequestRoute.CallDoesNotExist, Route(Request(SIPMethodsEnum.BYE, "ringing", inDialogue: true)));

    [Fact]
    public void OutOfDialogueOptionsGets405() =>
        Assert.Equal(RequestRoute.MethodNotAllowed, Route(Request(SIPMethodsEnum.OPTIONS, "probe")));

    [Fact]
    public void AckIsIgnored() =>
        Assert.Equal(RequestRoute.Ignore, Route(Request(SIPMethodsEnum.ACK, "gone", inDialogue: true)));

    [Fact]
    public void ReplacesForAnAnsweredCallIsLeftToIt() =>
        Assert.Equal(
            RequestRoute.LeaveToCall,
            Route(Request(SIPMethodsEnum.INVITE, "transfer", replaces: "answered;to-tag=a;from-tag=b")));

    [Fact]
    public void ReplacesForNoCallStartsANewOne() =>
        Assert.Equal(
            RequestRoute.NewCall,
            Route(Request(SIPMethodsEnum.INVITE, "transfer", replaces: "unknown;to-tag=a;from-tag=b")));
}
