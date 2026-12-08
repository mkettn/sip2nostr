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

    private const ushort GiftWrapKind = 1059;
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
    private Client? _client;
    private Task _dispatching = Task.CompletedTask;

    public NostrPaymentListener(NostrConfig nostr, PaymentConfig config, PaymentGate gate, TimeProvider time, ILogger logger)
    {
        _config = config;
        _gate = gate;
        _time = time;
        _logger = logger;
        _bridgeKeys = Keys.Parse(nostr.BridgeNsec!);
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

        _dispatching = Task.Run(() => DispatchAsync(_client.Notifications()));
        var since = _time.GetUtcNow() - GiftWrapBackdating - MaxMessageAge;
        var filter = new Filter()
            .Kind(new Kind(GiftWrapKind))
            .Pubkey(_bridgeKeys.PublicKey())
            .Since(Timestamp.FromSecs((ulong)since.ToUnixTimeSeconds()));
        await _client.Subscribe(ReqTarget.Auto([filter]));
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

        // The subscription reaches back two days, and the record of
        // transactions already counted doesn't survive a restart: without
        // this, every restart would count the last two days' payments again.
        var sentAt = DateTimeOffset.FromUnixTimeSeconds((long)rumor.CreatedAt().AsSecs());
        if (_time.GetUtcNow() - sentAt > MaxMessageAge)
        {
            return;
        }

        var paidNumbers = PaymentMessage.PaidNumbers(rumor.Content(), _config, out var transactionId, out var reason);
        if (paidNumbers is null)
        {
            _logger.Warning("Payment DM {TransactionId} from the notifier doesn't skip a hold: {Reason}.", transactionId, reason);
            return;
        }

        // The same DM arrives once per relay that has it.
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
            // A DM older than MaxMessageAge is dropped before it gets here,
            // so a record kept longer than that is all a repeat needs.
            var now = _time.GetUtcNow();
            foreach (var expired in _seenTransactions.Where(seen => now - seen.Value > MaxMessageAge * 2).Select(seen => seen.Key).ToList())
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

        await _client.Shutdown();
        await _dispatching;
        _client.Dispose();
    }
}
