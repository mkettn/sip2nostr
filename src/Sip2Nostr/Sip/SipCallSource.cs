using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using DnsClient;
using Serilog;
using SIPSorcery.Net;
using SIPSorcery.SIP;
using SIPSorcery.SIP.App;
using SIPSorceryMedia.Abstractions;
using Sip2Nostr.CallerList;
using Sip2Nostr.Config;
using Sip2Nostr.Dns;
using Sip2Nostr.Pipeline;

namespace Sip2Nostr.Sip;

public sealed class SipCallSource(AppConfig config, ILogger logger) : IAsyncDisposable
{
    private const int RegistrationExpirySeconds = 3600;
    private const int RegistrationAttemptTimeoutSeconds = 20;
    private const int MaxRegisterAttemptsBeforeTemporaryFailure = 3;

    private static readonly SDPWellKnownMediaFormatsEnum[] PreferredAudioFormats =
    [
        SDPWellKnownMediaFormatsEnum.PCMA,
        SDPWellKnownMediaFormatsEnum.PCMU,
    ];

    private readonly ConfiguredDnsResolver _dns = new(config.Dns);
    private readonly SIPTransport _sipTransport = new();
    private readonly CallerListGate _callerListGate = new(
        [new ConfigCallerListProvider(config.CallerList, !config.HoldActive, logger.ForContext<ConfigCallerListProvider>())],
        logger.ForContext<CallerListGate>());
    private SIPRegistrationUserAgent? _registration;
    private readonly ConcurrentDictionary<string, SIPUserAgent> _calls = new();
    private IPAddress _localMediaAddress = IPAddress.Any;
    private bool _registerRequestSent;
    private bool _registerResponseReceived;
    private bool _hasLoggedOperational;
    private string? _contactHost;
    private readonly ConcurrentDictionary<string, byte> _loggedInviteCallIds = new();
    private int _activeCalls;
    private CancellationToken _ct;

    private Func<Call, Task> _onIncomingCall = _ => Task.CompletedTask;

    public async Task StartAsync(Func<Call, Task> onIncomingCall, CancellationToken ct)
    {
        _onIncomingCall = onIncomingCall;
        _ct = ct;
        logger.Information("Starting SIP transport on UDP {ListenEndpoint}.", "0.0.0.0:5060");
        InstallSipTraceLogging();

        SIPUDPChannel sipChannel;
        try
        {
            sipChannel = new SIPUDPChannel(IPAddress.Any, 5060);
        }
        catch (ApplicationException exception) when (exception.Message.Contains("Unable to bind socket"))
        {
            throw new ConfigurationException(
                "Could not bind UDP port 5060 - it's likely already in use by another process " +
                "(a previous sip2nostr run that didn't exit cleanly, or another SIP application " +
                "such as a softphone still registered to the provider). Free the port and try again.",
                exception);
        }

        _sipTransport.AddSIPChannel(sipChannel);

        logger.Information("Resolving SIP provider host {ProviderHost}.", config.Sip.ProviderHost);
        IPAddress providerIp;
        try
        {
            providerIp = await _dns.ResolveAsync(config.Sip.ProviderHost, ct);
        }
        catch (Exception exception) when (exception is DnsResponseException or DnsResolutionException or SocketException)
        {
            throw new ConfigurationException(
                $"Could not resolve SIP provider host \"{config.Sip.ProviderHost}\": {exception.Message} - " +
                "check [sip].provider_host and [dns] network access.",
                exception);
        }

        var providerEndpoint = new SIPEndPoint(SIPProtocolsEnum.udp, providerIp, 5060);
        _localMediaAddress = GetLocalAddressFor(providerIp);
        _contactHost = string.IsNullOrWhiteSpace(config.Sip.ContactHost)
            ? _localMediaAddress.ToString()
            : config.Sip.ContactHost;
        logger.Information("Using SIP Contact host {ContactHost}.", _contactHost);
        var registrar = $"{config.Sip.ProviderHost}:5060";
        logger.Information(
            "Resolved SIP provider {ProviderHost} to {ProviderEndpoint}; local media address is {LocalMediaAddress}; registrar URI host remains {Registrar}.",
            config.Sip.ProviderHost,
            providerEndpoint,
            _localMediaAddress,
            registrar);
        InstallSipUriResolver(providerEndpoint);

        _sipTransport.SIPTransportRequestReceived += OnRequestReceived;
        logger.Information("SIP user agent is ready for inbound INVITE requests.");

        _registration = new SIPRegistrationUserAgent(
            _sipTransport,
            config.Sip.Username,
            config.Sip.Password,
            registrar,
            expiry: RegistrationExpirySeconds,
            maxRegistrationAttemptTimeout: RegistrationAttemptTimeoutSeconds,
            registerFailureRetryInterval: 30,
            maxRegisterAttempts: MaxRegisterAttemptsBeforeTemporaryFailure,
            exitOnUnequivocalFailure: false,
            sendUsernameInContactHeader: true);
        _registration.OverrideAllowHeader("INVITE,ACK,BYE,CANCEL,OPTIONS,PRACK,REFER,NOTIFY,SUBSCRIBE,INFO");
        _registration.RegistrationSuccessful += (uri, response) =>
        {
            logger.Information(
                "SIP registration succeeded for {RegistrationUri} with {StatusCode} {ReasonPhrase}.",
                uri,
                GetStatusCode(response),
                GetReasonPhrase(response));

            if (!_hasLoggedOperational)
            {
                _hasLoggedOperational = true;
                logger.Information("SIP connected.");
                logger.Information("sip2nostr operational.");
            }
        };
        _registration.RegistrationTemporaryFailure += (uri, response, error) =>
        {
            logger.Warning(
                "SIP registration temporary failure for {RegistrationUri}: {StatusCode} {ReasonPhrase}; {Error}. Will retry.",
                uri,
                GetStatusCode(response),
                GetReasonPhrase(response),
                error);
        };
        _registration.RegistrationFailed += (uri, response, error) =>
        {
            logger.Error(
                "SIP registration failed for {RegistrationUri}: {StatusCode} {ReasonPhrase}; {Error}.",
                uri,
                GetStatusCode(response),
                GetReasonPhrase(response),
                error);
        };
        _registration.RegistrationRemoved += (uri, response) =>
        {
            logger.Information(
                "SIP registration removed for {RegistrationUri} with {StatusCode} {ReasonPhrase}.",
                uri,
                GetStatusCode(response),
                GetReasonPhrase(response));
        };

        logger.Information(
            "Starting SIP registration as user {SipUsername} against {Registrar}; resolved endpoint: {ProviderEndpoint}; expiry: {RegistrationExpirySeconds}s; attempt timeout: {RegistrationAttemptTimeoutSeconds}s; max attempts before temporary failure: {MaxRegisterAttempts}.",
            config.Sip.Username,
            registrar,
            providerEndpoint,
            RegistrationExpirySeconds,
            RegistrationAttemptTimeoutSeconds,
            MaxRegisterAttemptsBeforeTemporaryFailure);
        _registration.Start();
        logger.Information("SIP registration agent started.");
        _ = MonitorRegistrationStartupAsync(_registration, ct);
    }

    private Task OnRequestReceived(SIPEndPoint localEndPoint, SIPEndPoint remoteEndPoint, SIPRequest request)
    {
        var calls = _calls.Select(call => new ActiveCall(call.Key, call.Value.Dialogue?.CallId)).ToArray();
        switch (SipRequestRouter.Route(request, calls))
        {
            case RequestRoute.NewCall:
                HandleIncomingCall(request, _ct);
                return Task.CompletedTask;
            case RequestRoute.LoopDetected:
                return Respond(request, SIPResponseStatusCodesEnum.LoopDetected);
            case RequestRoute.CallDoesNotExist:
                return Respond(request, SIPResponseStatusCodesEnum.CallLegTransactionDoesNotExist);
            case RequestRoute.MethodNotAllowed:
                return Respond(request, SIPResponseStatusCodesEnum.MethodNotAllowed);
            case RequestRoute.NotImplemented:
                return Respond(request, SIPResponseStatusCodesEnum.NotImplemented);
            default:
                return Task.CompletedTask;
        }
    }

    private Task Respond(SIPRequest request, SIPResponseStatusCodesEnum status)
    {
        logger.Information(
            "Answering {Method} for call-id {SipCallId} with {Status}.",
            request.Method,
            request.Header.CallId,
            status);
        if (request.Method == SIPMethodsEnum.INVITE)
        {
            RejectInvite(request, status);
            return Task.CompletedTask;
        }

        var response = SIPResponse.GetResponse(request, status, null);
        if (status == SIPResponseStatusCodesEnum.MethodNotAllowed)
        {
            response.Header.Allow = SipRequestRouter.Allow;
        }

        return _sipTransport.SendResponseAsync(response);
    }

    private SIPUserAgent CreateUserAgent()
    {
        var ua = new SIPUserAgent(_sipTransport, null, false, null);
        ua.OnTransactionStateChange += transaction =>
        {
            logger.Information(
                "SIP transaction state changed: {TransactionId}; method: {Method}; state: {State}.",
                transaction.TransactionId,
                transaction.TransactionRequest?.Method,
                transaction.TransactionState);
        };
        ua.OnTransactionTraceMessage += (transaction, message) =>
        {
            logger.Information(
                "SIP transaction trace: {TransactionId}; method: {Method}; {Message}",
                transaction.TransactionId,
                transaction.TransactionRequest?.Method,
                message);
        };
        ua.ServerCallCancelled += (_, cancelRequest) =>
        {
            logger.Information(
                "SIP server call cancelled by remote party; call-id: {CallId}; reason: {Reason}.",
                cancelRequest.Header.CallId,
                cancelRequest.Header.Reason);
        };
        ua.ServerCallRingTimeout += _ =>
        {
            logger.Warning("SIP server call ring timeout.");
        };
        return ua;
    }

    private void HandleIncomingCall(SIPRequest inviteRequest, CancellationToken ct)
    {
        logger.Information(
            "Incoming SIP call for {RequestUri}; from: {FromUri}.",
            inviteRequest.URI,
            inviteRequest.Header.From?.FromURI);

        if (Interlocked.Increment(ref _activeCalls) > config.Sip.MaxConcurrentCalls)
        {
            Interlocked.Decrement(ref _activeCalls);
            RejectBusy(inviteRequest);
            return;
        }

        var ua = CreateUserAgent();
        if (!_calls.TryAdd(inviteRequest.Header.CallId, ua))
        {
            ua.Close();
            Interlocked.Decrement(ref _activeCalls);
            _ = Respond(inviteRequest, SIPResponseStatusCodesEnum.LoopDetected);
            return;
        }

        _ = HandleIncomingCallSafeAsync(ua, inviteRequest, ct);
    }

    // Not ua.AcceptCall(...).Reject(...): AcceptCall sends 180 Ringing
    // before it can be rejected, so the busy caller would briefly hear
    // ringback.
    private void RejectBusy(SIPRequest inviteRequest)
    {
        logger.Information(
            "Already on {MaxConcurrentCalls} call(s); rejecting the call from {FromUri} as busy.",
            config.Sip.MaxConcurrentCalls,
            inviteRequest.Header.From?.FromURI);
        RejectInvite(inviteRequest, SIPResponseStatusCodesEnum.BusyHere);
    }

    private void RejectInvite(SIPRequest inviteRequest, SIPResponseStatusCodesEnum status)
    {
        var transaction = new UASInviteTransaction(_sipTransport, inviteRequest, null);
        var response = SIPResponse.GetResponse(inviteRequest, status, null);

        // GetResponse reuses the request's To header, and nothing else
        // tags it when no 180 went out first.
        response.Header.To.ToTag ??= transaction.LocalTag;
        transaction.SendFinalResponse(response);
    }

    private async Task HandleIncomingCallSafeAsync(SIPUserAgent ua, SIPRequest inviteRequest, CancellationToken ct)
    {
        try
        {
            await AcceptAndRouteCallAsync(ua, inviteRequest, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            logger.Information("Incoming call handling stopped because shutdown was requested.");
        }
        catch (Exception exception)
        {
            logger.Error(exception, "Incoming call handling failed for {RequestUri}.", inviteRequest.URI);
        }
        finally
        {
            ua.Close();
            _calls.TryRemove(KeyValuePair.Create(inviteRequest.Header.CallId, ua));
            Interlocked.Decrement(ref _activeCalls);
        }
    }

    private async Task AcceptAndRouteCallAsync(SIPUserAgent ua, SIPRequest inviteRequest, CancellationToken ct)
    {
        logger.Information("Accepting SIP call for {RequestUri}.", inviteRequest.URI);
        LogInviteSdp(inviteRequest);
        var selectedAudioFormat = SelectOfferedG711Format(inviteRequest);
        logger.Information("Selected SIP audio codec {AudioCodec} for the SDP answer.", selectedAudioFormat);

        var uas = ua.AcceptCall(inviteRequest);
        uas.ClientTransaction.OnAckReceived += (_, _, _, ackRequest) =>
        {
            logger.Information(
                "Received SIP ACK for answered INVITE; call-id: {CallId}; request URI: {RequestUri}; to tag: {ToTag}; from tag: {FromTag}.",
                ackRequest.Header.CallId,
                ackRequest.URI,
                ackRequest.Header.To?.ToTag,
                ackRequest.Header.From?.FromTag);
            return Task.FromResult(SocketError.Success);
        };
        logger.Information(
            "Accepted SIP INVITE with local transaction tag {LocalTag}; the caller is ringing.",
            uas.ClientTransaction.LocalTag);

        var rawCallerNumber = inviteRequest.Header.From?.FromURI?.User ?? string.Empty;
        var callerNumber = PhoneNumberNormalizer.Normalize(rawCallerNumber);
        logger.Information(
            "Caller number normalized to {CallerNumber} (raw: {RawCallerNumber}).",
            callerNumber,
            rawCallerNumber);

        if (!await _callerListGate.IsAllowedAsync(callerNumber, ct))
        {
            logger.Information("Caller {CallerNumber} is not allowed to reach this line; rejecting.", callerNumber);
            uas.Reject(SIPResponseStatusCodesEnum.Forbidden, null);
            return;
        }

        var sipMediaSession = new RTPSession(false, false, false);
        sipMediaSession.addTrack(CreateAudioTrack(selectedAudioFormat, MediaStreamStatusEnum.SendRecv));

        var callId = Guid.NewGuid().ToString();
        logger.Information("SIP call ringing with call-id {CallId}.", callId);

        var hangupTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnCallHungup(SIPDialogue _) => hangupTcs.TrySetResult();

        void OnCallCancelled(ISIPServerUserAgent _, SIPRequest __)
        {
            logger.Information("Caller {CallerNumber} cancelled call {CallId} while it was ringing.", callerNumber, callId);
            hangupTcs.TrySetResult();
        }

        void OnNoRingTimeout(ISIPServerUserAgent _)
        {
            logger.Warning("SIP INVITE for call {CallId} timed out while ringing; it can no longer be answered.", callId);
            hangupTcs.TrySetResult();
        }

        ua.OnCallHungup += OnCallHungup;
        uas.CallCancelled += OnCallCancelled;
        uas.NoRingTimeout += OnNoRingTimeout;
        using var ctReg = ct.Register(() => hangupTcs.TrySetResult());

        var answered = false;

        async Task<bool> AnswerCallAsync()
        {
            try
            {
                if (hangupTcs.Task.IsCompleted)
                {
                    logger.Information("Not answering call {CallId}; the caller is no longer on the line.", callId);
                    return false;
                }

                logger.Information("Answering SIP call {CallId}.", callId);
                var success = await ua.Answer(uas, sipMediaSession, null, _localMediaAddress);
                LogFinalInviteResponse(uas);
                if (!success)
                {
                    logger.Warning("SIP call answer failed for call {CallId}.", callId);
                    return false;
                }

                answered = true;
                logger.Information("SIP call answered with call-id {CallId}.", callId);
                return true;
            }
            catch (Exception exception)
            {
                logger.Error(exception, "Answering SIP call {CallId} failed.", callId);
                return false;
            }
        }

        var answerOnce = new Lazy<Task<bool>>(AnswerCallAsync, LazyThreadSafetyMode.ExecutionAndPublication);

        var call = new Call(
            callId,
            callerNumber,
            new AudioFormat(selectedAudioFormat),
            new RtpSessionCallAudio(sipMediaSession),
            () => answerOnce.Value,
            () =>
            {
                // ua.Hangup() only sends BYE for an established dialogue, so
                // a call nothing ever answered has to be turned down on its
                // still-pending INVITE transaction instead - otherwise the
                // caller keeps ringing until the provider gives up. Two
                // states can't take that 480 and aren't covered by
                // IsUASAnswered (which is "some final response was sent"):
                // a cancelled call, because sipsorcery raises CallCancelled
                // before it sends its own 487, so this can run while that
                // response is still in flight; and an expired transaction,
                // which has no final response and can't take one - sending
                // it re-registers the dead transaction with the transport
                // to retransmit at a caller who left minutes ago.
                if (uas.IsUASAnswered)
                {
                    ua.Hangup();
                }
                else if (uas.IsCancelled || uas.ClientTransaction.HasTimedOut)
                {
                    logger.Information(
                        "Call {CallId} was already cancelled or timed out; nothing left to turn down.",
                        callId);
                }
                else
                {
                    logger.Information("Nothing answered call {CallId}; turning it down.", callId);
                    uas.Reject(SIPResponseStatusCodesEnum.TemporarilyUnavailable, null);
                }

                return Task.CompletedTask;
            },
            hangupTcs.Task);

        try
        {
            await _onIncomingCall(call);
        }
        finally
        {
            ua.OnCallHungup -= OnCallHungup;
            uas.CallCancelled -= OnCallCancelled;
            uas.NoRingTimeout -= OnNoRingTimeout;

            // SIPUserAgent only takes ownership of the media session it's
            // handed at answer time, so an unanswered call's session is
            // still ours to close.
            if (!answered)
            {
                sipMediaSession.Close("call was never answered");
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        logger.Information("Stopping SIP registration and transport; sending zero-expiry REGISTER to remove the binding.");
        _registration?.Stop(sendZeroExpiryRegister: true);
        foreach (var ua in _calls.Values)
        {
            ua.Close();
        }

        _sipTransport.Shutdown();
        return ValueTask.CompletedTask;
    }

    private void InstallSipTraceLogging()
    {
        _sipTransport.CustomiseRequestHeader = (_, _, request) =>
        {
            if (request.Method == SIPMethodsEnum.REGISTER)
            {
                request.Header.Contact = SIPContactHeader.ParseContactHeader(
                    $"<sip:{config.Sip.Username}@{_contactHost}>;expires={RegistrationExpirySeconds}");
                request.Header.Allow = "INVITE,ACK,BYE,CANCEL,OPTIONS,PRACK,REFER,NOTIFY,SUBSCRIBE,INFO,MESSAGE";
            }

            return null;
        };

        _sipTransport.CustomiseResponseHeader = (local, remote, response) =>
        {
            if (response.Header.CSeqMethod == SIPMethodsEnum.INVITE)
            {
                if ((int)response.StatusCode >= 180)
                {
                    response.Header.Contact = SIPContactHeader.ParseContactHeader(
                        $"<sip:{config.Sip.Username}@{_contactHost}>");
                }

                if (response.StatusCode == 200)
                {
                    response.Header.Allow = "INVITE,ACK,BYE,CANCEL,OPTIONS,PRACK,REFER,NOTIFY,SUBSCRIBE,INFO,MESSAGE";
                    response.Header.Supported = "replaces,norefersub";
                    response.Header.ContentLength = response.Body?.Length ?? 0;
                }
            }

            logger.Information(
                "Preparing SIP response {StatusCode} {ReasonPhrase} for {CSeqMethod} from {LocalEndpoint} to {RemoteEndpoint}; call-id: {CallId}; contact: {Contact}; content-length: {ContentLength}; body length: {BodyLength}.",
                (int)response.StatusCode,
                response.ReasonPhrase,
                response.Header.CSeqMethod,
                local,
                remote,
                response.Header.CallId,
                FormatContacts(response.Header.Contact),
                response.Header.ContentLength,
                response.Body?.Length ?? 0);

            if (response.Header.CSeqMethod == SIPMethodsEnum.INVITE &&
                response.StatusCode == 200)
            {
                logger.Information("Prepared outbound SIP INVITE final response:\n{SipResponse}", response.ToString().Trim());
            }

            return null;
        };

        _sipTransport.SIPRequestInTraceEvent += (local, remote, request) =>
        {
            var isInviteRetransmit = request.Method == SIPMethodsEnum.INVITE &&
                !_loggedInviteCallIds.TryAdd(request.Header.CallId, 0);
            if (isInviteRetransmit)
            {
                logger.Debug(
                    "Retransmitted SIP INVITE in for {Uri} from {RemoteEndpoint} to {LocalEndpoint}; call-id: {CallId}.",
                    request.URI,
                    remote,
                    local,
                    request.Header.CallId);
                return;
            }

            logger.Information(
                "SIP request in {Method} {Uri} from {RemoteEndpoint} to {LocalEndpoint}; call-id: {CallId}; from: {FromUri}; to: {ToUri}; contact: {Contact}; via: {Via}.",
                request.Method,
                request.URI,
                remote,
                local,
                request.Header.CallId,
                request.Header.From?.FromURI,
                request.Header.To?.ToURI,
                FormatContacts(request.Header.Contact),
                request.Header.Vias?.TopViaHeader?.ToString() ?? "(none)");

            if (request.Method == SIPMethodsEnum.INVITE)
            {
                logger.Information("Incoming first INVITE raw SIP message:\n{SipRequest}", request.ToString().Trim());
            }
        };

        _sipTransport.SIPRequestOutTraceEvent += (local, remote, request) =>
        {
            if (request.Method == SIPMethodsEnum.REGISTER)
            {
                _registerRequestSent = true;
            }

            logger.Information(
                "SIP request out {Method} {Uri} from {LocalEndpoint} to {RemoteEndpoint}; call-id: {CallId}; contact: {Contact}; auth headers: {AuthHeaderCount}.",
                request.Method,
                request.URI,
                local,
                remote,
                request.Header.CallId,
                FormatContacts(request.Header.Contact),
                request.Header.AuthenticationHeaders.Count);
        };

        _sipTransport.SIPResponseInTraceEvent += (local, remote, response) =>
        {
            if (response.Header.CSeqMethod == SIPMethodsEnum.REGISTER)
            {
                _registerResponseReceived = true;
            }

            logger.Information(
                "SIP response in {StatusCode} {ReasonPhrase} for {CSeqMethod} from {RemoteEndpoint} to {LocalEndpoint}; call-id: {CallId}; contact: {Contact}; auth headers: {AuthHeaderCount}.",
                (int)response.StatusCode,
                response.ReasonPhrase,
                response.Header.CSeqMethod,
                remote,
                local,
                response.Header.CallId,
                FormatContacts(response.Header.Contact),
                response.Header.AuthenticationHeaders.Count);
        };

        _sipTransport.SIPResponseOutTraceEvent += (local, remote, response) =>
        {
            logger.Information(
                "SIP response out {StatusCode} {ReasonPhrase} from {LocalEndpoint} to {RemoteEndpoint}; call-id: {CallId}; contact: {Contact}; content-length: {ContentLength}; body length: {BodyLength}.",
                (int)response.StatusCode,
                response.ReasonPhrase,
                local,
                remote,
                response.Header.CallId,
                FormatContacts(response.Header.Contact),
                response.Header.ContentLength,
                response.Body?.Length ?? 0);

            if (response.Header.CSeqMethod == SIPMethodsEnum.INVITE &&
                response.StatusCode == 200)
            {
                logger.Information("SIP response out raw INVITE final response:\n{SipResponse}", response.ToString().Trim());
            }
        };

        _sipTransport.SIPResponseRetransmitTraceEvent += (transaction, response, retransmit) =>
        {
            if (retransmit <= 2 || retransmit % 5 == 0)
            {
                logger.Information(
                    "SIP response retransmit {Retransmit} for {CSeqMethod} {StatusCode} {ReasonPhrase}; transaction: {TransactionId}; call-id: {CallId}; contact: {Contact}; content-length: {ContentLength}; body length: {BodyLength}.",
                    retransmit,
                    response.Header.CSeqMethod,
                    (int)response.StatusCode,
                    response.ReasonPhrase,
                    transaction.TransactionId,
                    response.Header.CallId,
                    FormatContacts(response.Header.Contact),
                    response.Header.ContentLength,
                    response.Body?.Length ?? 0);
            }
            else
            {
                logger.Debug(
                    "SIP response retransmit {Retransmit} for {CSeqMethod} {StatusCode} {ReasonPhrase}; transaction: {TransactionId}; call-id: {CallId}.",
                    retransmit,
                    response.Header.CSeqMethod,
                    (int)response.StatusCode,
                    response.ReasonPhrase,
                    transaction.TransactionId,
                    response.Header.CallId);
            }

            if (response.Header.CSeqMethod == SIPMethodsEnum.INVITE &&
                response.StatusCode == 200)
            {
                logger.Debug("SIP response retransmit raw INVITE final response:\n{SipResponse}", response.ToString().Trim());
            }
        };

        _sipTransport.SIPBadRequestInTraceEvent += (local, remote, message, errorField, _) =>
        {
            logger.Warning(
                "Bad SIP request from {RemoteEndpoint} to {LocalEndpoint}: {Message}; field: {ErrorField}.",
                remote,
                local,
                message,
                errorField);
        };

        _sipTransport.SIPBadResponseInTraceEvent += (local, remote, message, errorField, _) =>
        {
            logger.Warning(
                "Bad SIP response from {RemoteEndpoint} to {LocalEndpoint}: {Message}; field: {ErrorField}.",
                remote,
                local,
                message,
                errorField);
        };
    }

    private void InstallSipUriResolver(SIPEndPoint providerEndpoint)
    {
        _sipTransport.ResolveSIPUriCallbackAsync = async (uri, _, cancellationToken) =>
        {
            if (IsConfiguredProvider(uri))
            {
                logger.Debug(
                    "Resolved SIP URI {SipUri} via configured resolver cache to {ProviderEndpoint}.",
                    uri,
                    providerEndpoint);
                return providerEndpoint;
            }

            var host = uri.MAddrOrHostAddress;
            var address = IPAddress.TryParse(host, out var literalAddress)
                ? literalAddress
                : await _dns.ResolveAsync(host, cancellationToken);
            var endpoint = new SIPEndPoint(uri.Protocol, address, GetSipPort(uri));
            logger.Debug(
                "Resolved SIP URI {SipUri} via configured resolver to {SipEndpoint}.",
                uri,
                endpoint);
            return endpoint;
        };

        _sipTransport.ResolveSIPUriFromCacheCallback = (uri, _) =>
        {
            if (IsConfiguredProvider(uri))
            {
                return providerEndpoint;
            }

            // Responses sent back to a caller are addressed using the literal IP
            // taken from the request's Via header (SIPTransport.SendResponseAsync
            // builds a lookup URI from Via's "received" address), never a hostname.
            // SIPSorcery's default resolver (SIPDns.ResolveFromCache) special-cases
            // this and returns immediately; our override must too, or every such
            // lookup misses this synchronous cache, falls through to the async
            // "kick off a background resolution and return SocketError.InProgress"
            // path in SIPTransport, and the response is silently never sent - the
            // call rings and answers locally but nothing ever reaches the caller.
            return IPAddress.TryParse(uri.MAddrOrHostAddress, out var literalAddress)
                ? new SIPEndPoint(uri.Protocol, literalAddress, GetSipPort(uri))
                : null;
        };
    }

    private static string FormatContacts(List<SIPContactHeader>? contacts) =>
        contacts is { Count: > 0 }
            ? string.Join(", ", contacts.Select(contact => contact.ToString()))
            : "(none)";

    private bool IsConfiguredProvider(SIPURI uri) =>
        string.Equals(uri.MAddrOrHostAddress, config.Sip.ProviderHost, StringComparison.OrdinalIgnoreCase);

    private static int GetSipPort(SIPURI uri)
    {
        var hostPort = uri.HostPort;
        var separatorIndex = hostPort.LastIndexOf(':');
        if (separatorIndex >= 0 &&
            separatorIndex < hostPort.Length - 1 &&
            int.TryParse(hostPort[(separatorIndex + 1)..], out var port))
        {
            return port;
        }

        return uri.Protocol == SIPProtocolsEnum.tls ? 5061 : 5060;
    }

    private async Task MonitorRegistrationStartupAsync(SIPRegistrationUserAgent registration, CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(RegistrationAttemptTimeoutSeconds + 5), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }

        if (!registration.IsRegistered)
        {
            logger.Warning(
                "SIP registration is still not complete after {ElapsedSeconds}s; REGISTER sent: {RegisterRequestSent}; REGISTER response received: {RegisterResponseReceived}; last attempt at {LastRegisterAttemptAt}.",
                RegistrationAttemptTimeoutSeconds + 5,
                _registerRequestSent,
                _registerResponseReceived,
                registration.LastRegisterAttemptAt);
        }
    }

    private static int? GetStatusCode(SIPResponse? response) =>
        response is null ? null : (int)response.StatusCode;

    private static string GetReasonPhrase(SIPResponse? response) =>
        response?.ReasonPhrase ?? "(no SIP response)";

    private static IPAddress GetLocalAddressFor(IPAddress remoteAddress)
    {
        using var socket = new Socket(remoteAddress.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        socket.Connect(remoteAddress, 5060);
        return ((IPEndPoint)socket.LocalEndPoint!).Address;
    }

    private static SDPWellKnownMediaFormatsEnum SelectOfferedG711Format(SIPRequest inviteRequest)
    {
        var offeredPayloads = GetOfferedAudioPayloads(inviteRequest.Body);
        foreach (var payload in offeredPayloads)
        {
            if (payload == "8")
            {
                return SDPWellKnownMediaFormatsEnum.PCMA;
            }

            if (payload == "0")
            {
                return SDPWellKnownMediaFormatsEnum.PCMU;
            }
        }

        return PreferredAudioFormats[0];
    }

    private static IEnumerable<string> GetOfferedAudioPayloads(string? sdp)
    {
        if (string.IsNullOrWhiteSpace(sdp))
        {
            yield break;
        }

        foreach (var line in sdp.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith("m=audio ", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (var index = 3; index < parts.Length; index++)
            {
                yield return parts[index];
            }

            yield break;
        }
    }

    private static MediaStreamTrack CreateAudioTrack(
        SDPWellKnownMediaFormatsEnum audioFormat,
        MediaStreamStatusEnum streamStatus) =>
        new(new AudioFormat(audioFormat), streamStatus);

    private void LogFinalInviteResponse(SIPServerUserAgent uas)
    {
        var response = uas.ClientTransaction.TransactionFinalResponse;
        if (response is null)
        {
            logger.Warning("SIP INVITE transaction has no final response to log after answer attempt.");
            return;
        }

        logger.Information("Actual final SIP INVITE response:\n{SipResponse}", response.ToString().Trim());
    }

    private void LogInviteSdp(SIPRequest inviteRequest)
    {
        if (string.IsNullOrWhiteSpace(inviteRequest.Body))
        {
            logger.Warning("Incoming INVITE has no SDP body.");
            return;
        }

        logger.Information("Incoming INVITE SDP offer:\n{SdpOffer}", inviteRequest.Body.Trim());
    }
}
