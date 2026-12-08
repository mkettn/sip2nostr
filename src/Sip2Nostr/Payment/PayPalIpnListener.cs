using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Serilog;
using Sip2Nostr.Config;
using Sip2Nostr.Voicemail;

namespace Sip2Nostr.Payment;

// Receives PayPal's Instant Payment Notifications and hands every
// payment PayPal confirms to the PaymentGate - see docs/payment.md.
public sealed class PayPalIpnListener : IAsyncDisposable
{
    private const int MaxBodyBytes = 64 * 1024;
    private const int MaxHandlers = 16;
    private static readonly TimeSpan BodyTimeout = TimeSpan.FromSeconds(10);

    // PayPal resends a notification for up to four days.
    private static readonly TimeSpan SeenTransactionLifetime = TimeSpan.FromDays(5);

    private readonly PayPalConfig _config;
    private readonly PaymentGate _gate;
    private readonly Action<SendJob> _enqueueNotice;
    private readonly HttpClient _http;
    private readonly ILogger _logger;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, DateTimeOffset> _seenTransactions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _handlers = new(MaxHandlers, MaxHandlers);
    private readonly ConcurrentDictionary<Task, byte> _inFlight = new();
    private Task _accepting = Task.CompletedTask;

    public Task WhenIdle => Task.WhenAll(_inFlight.Keys);

    public PayPalIpnListener(PayPalConfig config, PaymentGate gate, Action<SendJob> enqueueNotice, HttpClient http, ILogger logger)
    {
        _config = config;
        _gate = gate;
        _enqueueNotice = enqueueNotice;
        _http = http;
        _logger = logger;
    }

    private Uri VerifyUri => new(_config.Sandbox
        ? "https://ipnpb.sandbox.paypal.com/cgi-bin/webscr"
        : "https://ipnpb.paypal.com/cgi-bin/webscr");

    public void Start()
    {
        _listener.Prefixes.Add(_config.Listen);
        try
        {
            _listener.Start();
        }
        catch (HttpListenerException exception)
        {
            throw new ConfigurationException($"[paypal].listen \"{_config.Listen}\" can't be listened on: {exception.Message}");
        }

        _logger.Information("Listening for PayPal payment notifications on {Listen}.", _config.Listen);
        _accepting = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                return;
            }
            catch (HttpListenerException exception)
            {
                _logger.Warning(exception, "Accepting a PayPal payment notification failed.");
                continue;
            }

            // A full house answers 503 so PayPal resends later, instead of
            // letting a flood of posts each start a postback.
            if (!_handlers.Wait(0))
            {
                try
                {
                    context.Response.StatusCode = (int)HttpStatusCode.ServiceUnavailable;
                    context.Response.Close();
                }
                catch (Exception exception)
                {
                    _logger.Debug(exception, "Turning away a PayPal payment notification failed.");
                }

                continue;
            }

            // Tracked before it starts, so WhenIdle never misses a handler
            // that finished its first part synchronously.
            var tracked = new TaskCompletionSource();
            var handling = HandleWhenTrackedAsync(tracked.Task, context);
            _inFlight.TryAdd(handling, 0);
            _ = handling.ContinueWith(done => _inFlight.TryRemove(done, out _), TaskScheduler.Default);
            tracked.SetResult();
        }
    }

    private async Task HandleWhenTrackedAsync(Task tracked, HttpListenerContext context)
    {
        await tracked.ConfigureAwait(false);
        await HandleSafeAsync(context);
    }

    private async Task HandleSafeAsync(HttpListenerContext context)
    {
        try
        {
            await HandleAsync(context);
        }
        catch (Exception exception)
        {
            if (!_stop.IsCancellationRequested)
            {
                _logger.Warning(exception, "Handling a PayPal payment notification failed.");
            }
        }
        finally
        {
            _handlers.Release();
        }
    }

    // Answered only once PayPal has confirmed the message or said it's
    // not genuine: PayPal stops resending on a 200, so anything that goes
    // wrong before then leaves the 500 for it to try again later.
    private async Task HandleAsync(HttpListenerContext context)
    {
        var receivedAt = DateTimeOffset.UtcNow;
        using var response = context.Response;
        response.StatusCode = (int)HttpStatusCode.InternalServerError;

        // A request sent at once on a kept-alive connection to HttpListener
        // is occasionally dropped unanswered on Linux; a reverse proxy
        // reusing its upstream connection would turn that into a 502.
        response.KeepAlive = false;
        var body = context.Request.HttpMethod == "POST" ? await ReadBodyAsync(context.Request) : null;
        if (body is null)
        {
            response.StatusCode = (int)HttpStatusCode.BadRequest;
            return;
        }

        var fields = PayPalIpn.ParseForm(Encoding.UTF8.GetString(body));
        var notificationId = PayPalIpn.NotificationId(fields);

        // Anyone who finds the URL can post here; only PayPal's answer
        // to the unchanged message makes it a payment.
        bool verified;
        try
        {
            verified = await PostBackAsync(body);
        }
        catch (Exception exception) when (!_stop.IsCancellationRequested)
        {
            _logger.Warning(
                exception,
                "PayPal couldn't be asked to confirm payment notification {UnverifiedNotificationId}; it will resend it.",
                notificationId);
            return;
        }

        response.StatusCode = (int)HttpStatusCode.OK;
        if (!verified)
        {
            _logger.Warning("Ignoring payment notification {UnverifiedNotificationId}: PayPal didn't confirm it.", notificationId);
            return;
        }

        // Anyone can point their own PayPal transactions' notifications
        // here, and PayPal verifies those too; only your account's are
        // yours to hear about.
        if (!PayPalIpn.IsForReceiver(fields, _config))
        {
            _logger.Information("Ignoring PayPal notification {NotificationId}: it is for another account.", notificationId);
            return;
        }

        // PayPal can resend a notification whose 200 didn't reach it, so
        // the same one can arrive twice; a payment's later status (e.g.
        // Pending, then Completed) is a new notification.
        var transactionId = fields.GetValueOrDefault("txn_id") ?? string.Empty;
        var trackId = fields.GetValueOrDefault("ipn_track_id") ?? string.Empty;
        var notificationKey = transactionId.Length > 0
            ? $"txn:{transactionId}:{fields.GetValueOrDefault("payment_status")}"
            : trackId.Length > 0 ? $"ipn:{trackId}" : null;
        if (notificationKey is not null && !FirstTimeSeen(notificationKey))
        {
            return;
        }

        var paidNumbers = PayPalIpn.PaidNumbers(fields, _config, out var reason);
        SkippedHold? skipped = null;
        if (paidNumbers is null)
        {
            _logger.Information("PayPal notification {NotificationId} doesn't skip a hold: {Reason}.", notificationId, reason);
        }
        else
        {
            skipped = _gate.RecordPayment(paidNumbers);
        }

        var notice = PayPalIpn.Notice(fields, receivedAt, paidNumbers, reason, skipped);
        _enqueueNotice(new PaymentNoticeJob(notificationId, notice.ToJson()));
    }

    private async Task<byte[]?> ReadBodyAsync(HttpListenerRequest request)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        timeout.CancelAfter(BodyTimeout);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await request.InputStream.ReadAsync(chunk).AsTask().WaitAsync(timeout.Token)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private async Task<bool> PostBackAsync(byte[] body)
    {
        var validate = Encoding.ASCII.GetBytes("cmd=_notify-validate&");
        var content = new ByteArrayContent([.. validate, .. body]);
        content.Headers.ContentType = new("application/x-www-form-urlencoded");
        using var request = new HttpRequestMessage(HttpMethod.Post, VerifyUri) { Content = content };
        request.Headers.UserAgent.ParseAdd("sip2nostr");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await _http.SendAsync(request, timeout.Token);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadAsStringAsync(timeout.Token)).Trim() switch
        {
            "VERIFIED" => true,
            "INVALID" => false,
            var other => throw new HttpRequestException($"PayPal answered neither VERIFIED nor INVALID: \"{(other.Length > 80 ? other[..80] : other)}\""),
        };
    }

    private bool FirstTimeSeen(string transactionId)
    {
        lock (_seenTransactions)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var expired in _seenTransactions.Where(seen => now - seen.Value > SeenTransactionLifetime).Select(seen => seen.Key).ToList())
            {
                _seenTransactions.Remove(expired);
            }

            return _seenTransactions.TryAdd(transactionId, now);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_listener.IsListening)
        {
            _listener.Stop();
        }

        await _accepting;
        await WhenIdle;
        _listener.Close();
    }
}
