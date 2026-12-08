using System.Net;
using System.Net.Sockets;
using System.Text;
using Sip2Nostr.Config;
using System.Text.Json;
using Sip2Nostr.Payment;
using Sip2Nostr.Voicemail;
using Xunit;

namespace Sip2Nostr.Tests;

public class PaymentGateTests
{
    private readonly ManualTime _time = new();
    private readonly List<SendJob> _notices = [];
    private readonly PaymentGate _gate;

    public PaymentGateTests() => _gate = new PaymentGate(_time, Serilog.Core.Logger.None);

    private static PayPalConfig PayPal => new() { Enabled = true, ReceiverEmail = "me@example.com", MinAmount = 1.5 };

    [Theory]
    [InlineData("4930123456", "4930123456", true)]
    [InlineData("4930123456", "030123456", true)]
    [InlineData("4930123456", "30123456", true)]
    [InlineData("4930123456", "3456", false)]
    [InlineData("4930123456", "030123457", false)]
    [InlineData("030123456", "4930123456", true)]
    [InlineData("", "4930123456", false)]
    public void ANotedNumberMatchesTheCallerIdItEndsWith(string callerNumber, string paidNumber, bool matches) =>
        Assert.Equal(matches, PaymentGate.Matches(callerNumber, paidNumber));

    [Fact]
    public async Task APaymentDuringTheHoldSkipsIt()
    {
        var call = new CallPipelineTests.FakeCall("4930123456");
        var skipped = _gate.WhenSkippedAsync(call.Call, CancellationToken.None);
        Assert.False(skipped.IsCompleted);

        _gate.RecordPayment(["030123456"]);

        await skipped.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void APaymentForSomeoneElseLeavesTheHoldAlone()
    {
        var skipped = _gate.WhenSkippedAsync(new CallPipelineTests.FakeCall("4930123456").Call, CancellationToken.None);

        _gate.RecordPayment(["4940999999"]);

        Assert.False(skipped.IsCompleted);
    }

    [Fact]
    public void APaymentBeforeTheHoldSkipsTheNextOneOnly()
    {
        _gate.RecordPayment(["4930123456"]);

        Assert.True(_gate.WhenSkippedAsync(new CallPipelineTests.FakeCall("4930123456").Call, CancellationToken.None).IsCompletedSuccessfully);
        Assert.False(_gate.WhenSkippedAsync(new CallPipelineTests.FakeCall("4930123456").Call, CancellationToken.None).IsCompleted);
    }

    [Fact]
    public void AnUnclaimedPaymentExpires()
    {
        _gate.RecordPayment(["4930123456"]);
        _time.Now += PaymentGate.UnclaimedLifetime + TimeSpan.FromSeconds(1);

        Assert.False(_gate.WhenSkippedAsync(new CallPipelineTests.FakeCall("4930123456").Call, CancellationToken.None).IsCompleted);
    }

    [Fact]
    public void APaymentAfterTheHoldEndedIsKeptForTheNextCall()
    {
        using var hold = new CancellationTokenSource();
        var skipped = _gate.WhenSkippedAsync(new CallPipelineTests.FakeCall("4930123456").Call, hold.Token);
        hold.Cancel();
        Assert.True(skipped.IsCanceled);

        _gate.RecordPayment(["4930123456"]);

        Assert.True(_gate.WhenSkippedAsync(new CallPipelineTests.FakeCall("4930123456").Call, CancellationToken.None).IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData("Please put me through: +49 30 123456", "4930123456")]
    [InlineData("030/123456 thanks", "030123456")]
    [InlineData("0049 (30) 123-456", "4930123456")]
    [InlineData("+49 (0)30 123456", "4930123456")]
    [InlineData("ref 20261207, call me: 030 123456", "20261207,030123456")]
    [InlineData("for 2 minutes", "")]
    [InlineData("", "")]
    public void TheNumbersAreTakenFromTheNote(string note, string numbers) =>
        Assert.Equal(numbers, string.Join(',', PayPalIpn.NumbersInNote(note)));

    [Fact]
    public void ACompletedPaymentWithANumberCounts()
    {
        var fields = PayPalIpn.ParseForm(Ipn());

        Assert.Equal(["4930123456"], PayPalIpn.PaidNumbers(fields, PayPal, out _)!);
    }

    [Fact]
    public void TheNumberIsAlsoReadFromTheTransactionSubject()
    {
        var fields = PayPalIpn.ParseForm(Ipn(("memo", ""), ("transaction_subject", "030+123456")));

        Assert.Equal(["030123456"], PayPalIpn.PaidNumbers(fields, PayPal, out _)!);
    }

    [Theory]
    [InlineData("payment_status", "Pending", "status")]
    [InlineData("receiver_email", "other%40example.com", "another account")]
    [InlineData("mc_currency", "USD", "USD")]
    [InlineData("mc_gross", "1.49", "less than")]
    [InlineData("mc_gross", "-2.00", "less than")]
    [InlineData("memo", "hi", "no phone number")]
    public void APaymentThatDoesNotFitIsRefused(string key, string value, string reason)
    {
        var fields = PayPalIpn.ParseForm(Ipn((key, value)));

        Assert.Null(PayPalIpn.PaidNumbers(fields, PayPal, out var why));
        Assert.Contains(reason, why);
    }

    [Fact]
    public void TheReceiverEmailIsComparedIgnoringCase() =>
        Assert.NotNull(PayPalIpn.PaidNumbers(PayPalIpn.ParseForm(Ipn(("receiver_email", "Me%40Example.com"))), PayPal, out _));

    [Fact]
    public async Task TheListenerRecordsAPaymentPayPalConfirmsOnce()
    {
        var verifier = new FakePayPal("VERIFIED");
        var call = new CallPipelineTests.FakeCall("4930123456");
        var skipped = _gate.WhenSkippedAsync(call.Call, CancellationToken.None);
        var second = _gate.WhenSkippedAsync(call.Call, CancellationToken.None);

        await using (var listener = StartListener(verifier, out var url))
        {
            using var client = NotifyingClient();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var response = await client.PostAsync(url, new StringContent(Ipn(), Encoding.ASCII, "application/x-www-form-urlencoded"));
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            await verifier.Calls(2).WaitAsync(TimeSpan.FromSeconds(5));
            await listener.WhenIdle.WaitAsync(TimeSpan.FromSeconds(5));
        }

        await skipped.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.StartsWith("cmd=_notify-validate&", verifier.LastBody);
        Assert.EndsWith(Ipn(), verifier.LastBody);
        Assert.False(second.IsCompleted);

        var notice = Assert.IsType<PaymentNoticeJob>(Assert.Single(_notices));
        Assert.Equal("61E67681CH3238416", notice.TransactionId);
        using var json = JsonDocument.Parse(notice.Json);
        Assert.Equal(call.Call.CallId, json.RootElement.GetProperty("call_id").GetString());
        Assert.Equal(PaymentOutcome.HoldSkipped, json.RootElement.GetProperty("outcome").GetString());
        Assert.Equal("4930123456", json.RootElement.GetProperty("caller_number").GetString());
    }

    [Fact]
    public async Task TheListenerIgnoresANotificationPayPalDoesNotConfirm()
    {
        var verifier = new FakePayPal("INVALID");
        var skipped = _gate.WhenSkippedAsync(new CallPipelineTests.FakeCall("4930123456").Call, CancellationToken.None);

        await using (var listener = StartListener(verifier, out var url))
        {
            using var client = NotifyingClient();
            await client.PostAsync(url, new StringContent(Ipn(), Encoding.ASCII, "application/x-www-form-urlencoded"));
            await verifier.Calls(1).WaitAsync(TimeSpan.FromSeconds(5));
            await listener.WhenIdle.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.False(skipped.IsCompleted);
        Assert.Empty(_notices);
    }

    [Fact]
    public async Task TheListenerForwardsEachStatusOfAPaymentOnce()
    {
        var verifier = new FakePayPal("VERIFIED");

        await using (var listener = StartListener(verifier, out var url))
        {
            using var client = NotifyingClient();
            foreach (var status in new[] { "Pending", "Pending", "Completed" })
            {
                await client.PostAsync(url, new StringContent(Ipn(("payment_status", status)), Encoding.ASCII, "application/x-www-form-urlencoded"));
            }

            await listener.WhenIdle.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(
            [PaymentOutcome.NotCounted, PaymentOutcome.KeptForNextCall],
            _notices.Select(notice => JsonDocument.Parse(((PaymentNoticeJob)notice).Json).RootElement.GetProperty("outcome").GetString()));
    }

    [Fact]
    public async Task TheListenerForwardsNotificationsWithoutATransactionIdByTheirTrackId()
    {
        var verifier = new FakePayPal("VERIFIED");

        await using (var listener = StartListener(verifier, out var url))
        {
            using var client = NotifyingClient();
            foreach (var trackId in new[] { "track-1", "track-2", "track-1" })
            {
                var body = Ipn(("txn_id", ""), ("txn_type", "subscr_signup"), ("payment_status", ""), ("ipn_track_id", trackId));
                await client.PostAsync(url, new StringContent(body, Encoding.ASCII, "application/x-www-form-urlencoded"));
            }

            await listener.WhenIdle.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(2, _notices.Count);
        using var json = JsonDocument.Parse(((PaymentNoticeJob)_notices[0]).Json);
        Assert.False(json.RootElement.TryGetProperty("transaction_id", out _));
        Assert.False(json.RootElement.TryGetProperty("status", out _));
    }

    [Fact]
    public async Task TheListenerDropsNotificationsForAnotherAccount()
    {
        var verifier = new FakePayPal("VERIFIED");
        var skipped = _gate.WhenSkippedAsync(new CallPipelineTests.FakeCall("4930123456").Call, CancellationToken.None);

        await using (var listener = StartListener(verifier, out var url))
        {
            using var client = NotifyingClient();
            await client.PostAsync(url, new StringContent(Ipn(("receiver_email", "someone%40example.org")), Encoding.ASCII, "application/x-www-form-urlencoded"));
            await listener.WhenIdle.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Empty(_notices);
        Assert.False(skipped.IsCompleted);
    }

    [Fact]
    public void TheNoticeEscapesTheNote()
    {
        var fields = PayPalIpn.ParseForm(Ipn(("memo", "say+%22hi%22%0Anow+%E2%9C%93")));

        using var json = JsonDocument.Parse(PayPalIpn.Notice(fields, DateTimeOffset.UtcNow, null, "x", null).ToJson());

        Assert.Equal("say \"hi\"\nnow \u2713", json.RootElement.GetProperty("note").GetString());
    }

    [Fact]
    public void ARefundNoticeNamesThePaymentItRefunds()
    {
        var fields = PayPalIpn.ParseForm(Ipn(("txn_id", "REFUND1"), ("parent_txn_id", "61E67681CH3238416"), ("payment_status", "Refunded"), ("reason_code", "refund"), ("mc_gross", "-1.50")));

        using var json = JsonDocument.Parse(PayPalIpn.Notice(fields, DateTimeOffset.UtcNow, null, "x", null).ToJson());

        Assert.Equal("61E67681CH3238416", json.RootElement.GetProperty("parent_transaction_id").GetString());
        Assert.Equal("refund", json.RootElement.GetProperty("reason_code").GetString());
    }

    [Fact]
    public void TheNoticeCarriesThePaymentAndWhatItDid()
    {
        var fields = PayPalIpn.ParseForm(Ipn(("first_name", "Jane"), ("last_name", "Doe"), ("payer_email", "jane%40example.com")));
        var received = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);

        var json = PayPalIpn.Notice(fields, received, ["4930123456"], string.Empty, new SkippedHold("call-1", "4930123456")).ToJson();

        Assert.Equal(
            ("{'type':'paypal_payment','transaction_id':'61E67681CH3238416','transaction_type':'send_money','status':'Completed'," +
             "'amount':'1.50','currency':'EUR','payer_name':'Jane Doe','payer_email':'jane@example.com','note':'+49 30 123456'," +
             "'received_at':'2026-12-08T10:00:00+00:00','outcome':'hold_skipped','phone_numbers':['4930123456']," +
             "'call_id':'call-1','caller_number':'4930123456'}").Replace('\'', '"'),
            json);
    }

    [Fact]
    public void ANoticeForAPaymentThatDidNotCountSaysWhy()
    {
        var fields = PayPalIpn.ParseForm(Ipn(("memo", "thanks")));
        var paidNumbers = PayPalIpn.PaidNumbers(fields, PayPal, out var reason);

        using var json = JsonDocument.Parse(PayPalIpn.Notice(fields, DateTimeOffset.UtcNow, paidNumbers, reason, null).ToJson());

        Assert.Equal(PaymentOutcome.NotCounted, json.RootElement.GetProperty("outcome").GetString());
        Assert.Equal("its note holds no phone number", json.RootElement.GetProperty("reason").GetString());
        Assert.False(json.RootElement.TryGetProperty("call_id", out _));
    }

    [Theory]
    [InlineData("INVALID", HttpStatusCode.OK)]
    [InlineData(null, HttpStatusCode.InternalServerError)]
    [InlineData("<html>maintenance</html>", HttpStatusCode.InternalServerError)]
    public async Task TheListenerAnswersOnlyOncePayPalHasAnswered(string? answer, HttpStatusCode expected)
    {
        var verifier = new FakePayPal(answer);

        await using var listener = StartListener(verifier, out var url);
        using var client = NotifyingClient();
        var response = await client.PostAsync(url, new StringContent(Ipn(), Encoding.ASCII, "application/x-www-form-urlencoded"));

        Assert.Equal(expected, response.StatusCode);
    }

    // One connection per notification, as PayPal sends them: reusing a
    // kept-alive connection to HttpListener intermittently fails with
    // "the response ended prematurely" on Linux.
    private static HttpClient NotifyingClient()
    {
        var client = new HttpClient();
        client.DefaultRequestHeaders.ConnectionClose = true;
        return client;
    }

    private PayPalIpnListener StartListener(FakePayPal verifier, out string url)
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        url = $"http://127.0.0.1:{port}/paypal/ipn/";
        var config = new PayPalConfig { Enabled = true, ReceiverEmail = "me@example.com", MinAmount = 1.5, Listen = url };
        var listener = new PayPalIpnListener(config, _gate, _notices.Add, new HttpClient(verifier), Serilog.Core.Logger.None);
        listener.Start();
        return listener;
    }

    private static string Ipn(params (string Key, string Value)[] overrides)
    {
        var fields = new Dictionary<string, string>
        {
            ["txn_type"] = "send_money",
            ["txn_id"] = "61E67681CH3238416",
            ["payment_status"] = "Completed",
            ["receiver_email"] = "me%40example.com",
            ["mc_currency"] = "EUR",
            ["mc_gross"] = "1.50",
            ["memo"] = "%2B49+30+123456",
        };
        foreach (var (key, value) in overrides)
        {
            fields[key] = value;
        }

        return string.Join('&', fields.Select(field => $"{field.Key}={field.Value}"));
    }

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakePayPal(string? answer) : HttpMessageHandler
    {
        private readonly object _lock = new();
        private readonly List<(int Count, TaskCompletionSource Reached)> _waits = [];
        private int _calls;

        public string LastBody { get; private set; } = string.Empty;

        public Task Calls(int count)
        {
            lock (_lock)
            {
                var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (_calls >= count)
                {
                    reached.SetResult();
                }
                else
                {
                    _waits.Add((count, reached));
                }

                return reached.Task;
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastBody = await request.Content!.ReadAsStringAsync(ct);
            lock (_lock)
            {
                _calls++;
                foreach (var wait in _waits.Where(wait => wait.Count <= _calls))
                {
                    wait.Reached.TrySetResult();
                }
            }

            return answer is null
                ? throw new HttpRequestException("PayPal unreachable")
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer) };
        }
    }
}
