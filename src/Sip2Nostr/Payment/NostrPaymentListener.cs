using Nostr.Sdk;
using Serilog;
using Sip2Nostr.Config;
using Sip2Nostr.Signaling;

namespace Sip2Nostr.Payment;

// Receives the NIP-17 DMs notifier_npub sends the bridge for each
// incoming payment and hands every payment that counts to the
// PaymentGate - see docs/payment.md.
public sealed class NostrPaymentListener : IAsyncDisposable
{
    public static readonly TimeSpan MaxMessageAge = TimeSpan.FromMinutes(10);

    // A notifier's clock running a little fast isn't a reason to drop
    // its payment; one far ahead would outlast the record of repeats.
    public static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(2);

    private const ushort GiftWrapKind = 1059;
    private const string SubscriptionId = "sip2nostr-payments";
    private static readonly TimeSpan ResubscribeInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SeenTransactionLifetime = TimeSpan.FromDays(1);
    private const ushort PrivateMessageKind = 14;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    // NIP-59 backdates a gift wrap's created_at by up to two days, so a
    // subscription starting now would miss a DM sent a moment ago.
    private static readonly TimeSpan GiftWrapBackdating = TimeSpan.FromDays(2);

    private readonly PaymentConfig _config;
    private readonly PaymentGate _gate;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Keys _bridgeKeys;
    private readonly PublicKey _notifier;
    private readonly List<RelayUrl> _relays;
    private readonly Dictionary<string, DateTimeOffset> _seenTransactions = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private Client? _client;
    private Filter? _filter;
    private DateTimeOffset _startedAt;
    private Task _dispatching = Task.CompletedTask;
    private Task _resubscribing = Task.CompletedTask;

    public NostrPaymentListener(NostrConfig nostr, PaymentConfig config, PaymentGate gate, TimeProvider time, ILogger logger)
    {
        _config = config;
        _gate = gate;
        _time = time;
        _logger = logger;
        _bridgeKeys = Keys.Parse(nostr.BridgeNsec!);
        _startedAt = time.GetUtcNow();
        _notifier = PublicKey.Parse(config.NotifierNpub!);
        _relays = nostr.Relays.Select(RelayUrl.Parse).ToList();
    }

    public async Task StartAsync()
    {
        _client = new ClientBuilder().Build();
        var connected = await RelayConnector.ConnectAsync(_client, _relays, ConnectTimeout, _logger);
        _logger.Information(
            "Listening for payment DMs from {NotifierNpub} on {ConnectedCount}/{TotalCount} relay(s).",
            _config.NotifierNpub,
            connected.Count,
            _relays.Count);

        // TryConnect leaves a relay that failed for good; this keeps
        // retrying it in the background, like a relay that drops later.
        await _client.Connect(null);

        // Taken before subscribing: the stream only carries events that
        // arrive after it exists.
        var notifications = _client.Notifications();
        _dispatching = Task.Run(() => DispatchAsync(notifications));

        _startedAt = _time.GetUtcNow();
        var since = _startedAt - GiftWrapBackdating - MaxMessageAge;
        _filter = new Filter()
            .Kind(new Kind(GiftWrapKind))
            .Pubkey(_bridgeKeys.PublicKey())
            .Since(Timestamp.FromSecs((ulong)since.ToUnixTimeSeconds()));
        await SubscribeWhereMissingAsync();
        _resubscribing = ResubscribeAsync(_stop.Token);
    }

    // A REQ to a relay that isn't connected is dropped rather than kept for
    // later, so a relay that only comes up after startup is subscribed
    // here once it does.
    private async Task ResubscribeAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(ResubscribeInterval, _time, ct);
                await SubscribeWhereMissingAsync();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task SubscribeWhereMissingAsync()
    {
        foreach (var url in _relays)
        {
            try
            {
                var relay = await _client!.Relay(url);
                if (relay is null || relay.Status() != RelayStatus.Connected || await relay.Subscription(SubscriptionId) is { Length: > 0 })
                {
                    continue;
                }

                await relay.Subscribe(_filter!, SubscriptionId, null);
                _logger.Debug("Subscribed to payment DMs on {RelayUrl}.", url);
            }
            catch (Exception exception)
            {
                _logger.Debug(exception, "Subscribing to payment DMs on {RelayUrl} failed; trying again later.", url);
            }
        }
    }

    public async Task HandleGiftWrapAsync(Event wrap)
    {
        UnwrappedGift gift;
        try
        {
            gift = await UnwrappedGift.FromGiftWrapAsync(_bridgeKeys, wrap);
        }
        catch (Exception)
        {
            // Not for the bridge, or malformed: nothing to act on.
            return;
        }

        var rumor = gift.Rumor();
        if (!gift.Sender().Equals(_notifier) || !rumor.Author().Equals(_notifier))
        {
            _logger.Debug("Ignoring a DM from {Sender}: only {NotifierNpub} reports payments.", gift.Sender().ToBech32(), _config.NotifierNpub);
            return;
        }

        if (rumor.Kind().AsU16() != PrivateMessageKind)
        {
            return;
        }

        var paidNumbers = PaymentMessage.PaidNumbers(rumor.Content(), _config, out var transactionId, out var reason);

        // The subscription reaches back two days, and the record of
        // transactions already counted doesn't survive a restart: without
        // this, every restart would count the last two days' payments again.
        var sentAt = DateTimeOffset.FromUnixTimeSeconds((long)rumor.CreatedAt().AsSecs());
        var now = _time.GetUtcNow();
        if (now - sentAt > MaxMessageAge)
        {
            // Sent while sip2nostr was running, it's a payment that arrived
            // too late to count, which whoever answers for it needs to know.
            _logger.Write(
                sentAt >= _startedAt ? Serilog.Events.LogEventLevel.Warning : Serilog.Events.LogEventLevel.Debug,
                "Ignoring payment DM {TransactionId} from the notifier: sent at {SentAt}, more than {MaxAgeMinutes} minutes ago.",
                transactionId,
                sentAt,
                MaxMessageAge.TotalMinutes);
            return;
        }

        if (sentAt - now > MaxClockSkew)
        {
            _logger.Warning(
                "Ignoring payment DM {TransactionId} from the notifier: dated {SentAt}, in the future; check the notifier's clock.",
                transactionId,
                sentAt);
            return;
        }

        if (paidNumbers is null)
        {
            _logger.Warning("Payment DM {TransactionId} from the notifier doesn't skip a hold: {Reason}.", transactionId, reason);
            return;
        }

        // A notifier that resends a payment wraps it anew, so the relays
        // see a new event; the transaction is what repeats.
        if (!FirstTimeSeen(transactionId))
        {
            return;
        }

        _gate.RecordPayment(paidNumbers);
    }

    private async Task DispatchAsync(ClientNotificationStream notifications)
    {
        while (true)
        {
            switch (await notifications.Next())
            {
                case null:
                case ClientNotification.Shutdown:
                    return;
                case ClientNotification.NewEvent newEvent:
                    try
                    {
                        await HandleGiftWrapAsync(newEvent.Event);
                    }
                    catch (Exception exception)
                    {
                        _logger.Warning(exception, "Handling a payment DM failed.");
                    }

                    break;
            }
        }
    }

    private bool FirstTimeSeen(string transactionId)
    {
        lock (_seenTransactions)
        {
            // Kept well past MaxMessageAge: a notifier that resends a
            // payment later dates the new message anew.
            var now = _time.GetUtcNow();
            foreach (var expired in _seenTransactions.Where(seen => now - seen.Value > SeenTransactionLifetime).Select(seen => seen.Key).ToList())
            {
                _seenTransactions.Remove(expired);
            }

            return _seenTransactions.TryAdd(transactionId, now);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is null)
        {
            return;
        }

        _stop.Cancel();
        await _resubscribing;
        await _client.Shutdown();
        await _dispatching;
        _client.Dispose();
    }
}
