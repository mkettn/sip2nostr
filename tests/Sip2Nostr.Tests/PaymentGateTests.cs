using System.Net;
using System.Net.Sockets;
using System.Text;
using Sip2Nostr.Config;
using Sip2Nostr.Payment;
using Xunit;

namespace Sip2Nostr.Tests;

public class PaymentGateTests
{
    private readonly ManualTime _time = new();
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
            using var client = new HttpClient();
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
    }

    [Fact]
    public async Task TheListenerIgnoresANotificationPayPalDoesNotConfirm()
    {
        var verifier = new FakePayPal("INVALID");
        var skipped = _gate.WhenSkippedAsync(new CallPipelineTests.FakeCall("4930123456").Call, CancellationToken.None);

        await using (var listener = StartListener(verifier, out var url))
        {
            using var client = new HttpClient();
            await client.PostAsync(url, new StringContent(Ipn(), Encoding.ASCII, "application/x-www-form-urlencoded"));
            await verifier.Calls(1).WaitAsync(TimeSpan.FromSeconds(5));
            await listener.WhenIdle.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.False(skipped.IsCompleted);
    }

    [Theory]
    [InlineData("INVALID", HttpStatusCode.OK)]
    [InlineData(null, HttpStatusCode.InternalServerError)]
    [InlineData("<html>maintenance</html>", HttpStatusCode.InternalServerError)]
    public async Task TheListenerAnswersOnlyOncePayPalHasAnswered(string? answer, HttpStatusCode expected)
    {
        var verifier = new FakePayPal(answer);

        await using var listener = StartListener(verifier, out var url);
        using var client = new HttpClient();
        var response = await client.PostAsync(url, new StringContent(Ipn(), Encoding.ASCII, "application/x-www-form-urlencoded"));

        Assert.Equal(expected, response.StatusCode);
    }

    private PayPalIpnListener StartListener(FakePayPal verifier, out string url)
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        url = $"http://127.0.0.1:{port}/paypal/ipn/";
        var config = new PayPalConfig { Enabled = true, ReceiverEmail = "me@example.com", MinAmount = 1.5, Listen = url };
        var listener = new PayPalIpnListener(config, _gate, new HttpClient(verifier), Serilog.Core.Logger.None);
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
