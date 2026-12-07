using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Serilog;
using Sip2Nostr.Config;

namespace Sip2Nostr.Payment;

// Receives PayPal's Instant Payment Notifications and hands every
// payment PayPal confirms to the PaymentGate - see docs/payment.md.
public sealed class PayPalIpnListener : IAsyncDisposable
{
    private const int MaxBodyBytes = 64 * 1024;
    private const int MaxHandlers = 16;
    private const int VerifyAttempts = 3;
    private static readonly TimeSpan BodyTimeout = TimeSpan.FromSeconds(10);

    // PayPal resends a notification for up to four days.
    private static readonly TimeSpan SeenTransactionLifetime = TimeSpan.FromDays(5);

    private readonly PayPalConfig _config;
    private readonly PaymentGate _gate;
    private readonly HttpClient _http;
    private readonly ILogger _logger;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, DateTimeOffset> _seenTransactions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _handlers = new(MaxHandlers, MaxHandlers);
    private readonly ConcurrentDictionary<Task, byte> _inFlight = new();
    private Task _accepting = Task.CompletedTask;

    public Task WhenIdle => Task.WhenAll(_inFlight.Keys);

    public PayPalIpnListener(PayPalConfig config, PaymentGate gate, HttpClient http, ILogger logger)
    {
        _config = config;
        _gate = gate;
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
                context.Response.StatusCode = (int)HttpStatusCode.ServiceUnavailable;
                context.Response.Close();
                continue;
            }

            var handling = HandleSafeAsync(context);
            _inFlight.TryAdd(handling, 0);
            _ = handling.ContinueWith(done => _inFlight.TryRemove(done, out _), TaskScheduler.Default);
        }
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

    private async Task HandleAsync(HttpListenerContext context)
    {
        byte[]? body;
        using (context.Response)
        {
            body = context.Request.HttpMethod == "POST" ? await ReadBodyAsync(context.Request) : null;
            context.Response.StatusCode = body is null ? (int)HttpStatusCode.BadRequest : (int)HttpStatusCode.OK;
        }

        if (body is null)
        {
            return;
        }

        var fields = PayPalIpn.ParseForm(Encoding.UTF8.GetString(body));

        // Anyone who finds the URL can post here; only PayPal's answer
        // to the unchanged message makes it a payment.
        var verified = await VerifyAsync(body);
        if (verified is not true)
        {
            _logger.Warning(
                verified is null
                    ? "PayPal couldn't be asked to confirm payment notification {UnverifiedTransactionId}; check it in your PayPal account."
                    : "Ignoring payment notification {UnverifiedTransactionId}: PayPal didn't confirm it.",
                fields.GetValueOrDefault("txn_id"));
            return;
        }

        var paidNumbers = PayPalIpn.PaidNumbers(fields, _config, out var reason);
        if (paidNumbers is null)
        {
            _logger.Information("PayPal payment {TransactionId} doesn't skip a hold: {Reason}.", fields.GetValueOrDefault("txn_id"), reason);
            return;
        }

        // PayPal resends a notification until it gets a 200 it saw, so the
        // same payment can arrive twice.
        if (!FirstTimeSeen(fields.GetValueOrDefault("txn_id") ?? string.Empty))
        {
            return;
        }

        _gate.RecordPayment(paidNumbers);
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

    // Null when PayPal couldn't be reached: the 200 already went out, so
    // PayPal won't resend, and a dropped postback would lose a payment.
    private async Task<bool?> VerifyAsync(byte[] body)
    {
        for (var attempt = 1; attempt <= VerifyAttempts; attempt++)
        {
            try
            {
                return await PostBackAsync(body);
            }
            catch (Exception exception) when (!_stop.IsCancellationRequested)
            {
                _logger.Warning(exception, "Asking PayPal to confirm a payment notification failed (attempt {Attempt} of {Attempts}).", attempt, VerifyAttempts);
            }

            if (attempt < VerifyAttempts)
            {
                await Task.Delay(TimeSpan.FromSeconds(5 * attempt), _stop.Token);
            }
        }

        return null;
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
        var answer = await response.Content.ReadAsStringAsync(timeout.Token);
        return answer.Trim() == "VERIFIED";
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
