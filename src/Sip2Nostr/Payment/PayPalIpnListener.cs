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
    private static readonly TimeSpan SeenTransactionLifetime = TimeSpan.FromDays(1);

    private readonly PayPalConfig _config;
    private readonly PaymentGate _gate;
    private readonly HttpClient _http;
    private readonly ILogger _logger;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, DateTimeOffset> _seenTransactions = new(StringComparer.Ordinal);
    private Task _accepting = Task.CompletedTask;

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

            _ = HandleSafeAsync(context);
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

        // Anyone who finds the URL can post here; only PayPal's answer
        // to the unchanged message makes it a payment.
        if (!await VerifyAsync(body))
        {
            _logger.Warning("Ignoring a payment notification PayPal didn't confirm.");
            return;
        }

        var fields = PayPalIpn.ParseForm(Encoding.UTF8.GetString(body));
        var paidNumber = PayPalIpn.PaidNumber(fields, _config, out var reason);
        if (paidNumber is null)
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

        _gate.RecordPayment(paidNumber);
    }

    private static async Task<byte[]?> ReadBodyAsync(HttpListenerRequest request)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await request.InputStream.ReadAsync(chunk)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private async Task<bool> VerifyAsync(byte[] body)
    {
        var validate = Encoding.ASCII.GetBytes("cmd=_notify-validate&");
        var content = new ByteArrayContent([.. validate, .. body]);
        content.Headers.ContentType = new("application/x-www-form-urlencoded");
        using var request = new HttpRequestMessage(HttpMethod.Post, VerifyUri) { Content = content };
        request.Headers.UserAgent.ParseAdd("sip2nostr");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await _http.SendAsync(request, timeout.Token);
        var answer = await response.Content.ReadAsStringAsync(timeout.Token);
        return response.IsSuccessStatusCode && answer.Trim() == "VERIFIED";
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
        _listener.Close();
    }
}
