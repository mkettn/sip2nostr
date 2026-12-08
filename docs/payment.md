# Paying to Skip the Hold

A caller on hold (`docs/hold.md`) can pay to be put through straight
away. sip2nostr doesn't talk to a payment service itself: something you
run - a bot watching your PayPal account, say - sends the bridge an
encrypted Nostr DM for every payment that comes in. If the note on the
payment holds the caller's phone number, their hold ends and
`NosCallStage` rings you. Opt-in: `[payment].enabled` defaults to
`false`, and it only applies while the hold does (`[hold].enabled` and
`[nostr].enabled`).

sip2nostr plays nothing extra for this: tell callers how to pay in your
`[hold].sound`, e.g. "To be put through now, send 2 euros with PayPal to
me@example.com and write your phone number in the note." A hold whose
length is the sound's own (`delay_seconds` unset) ends when the
instructions do, so give `delay_seconds` enough time to pay as well.

## Setting it up

- `[payment].notifier_npub` is the Nostr identity that sends the payment
  DMs. DMs from anyone else are ignored, so a stranger can't skip a hold
  with a made-up payment; keep that key for the notifier alone.
- `[payment].min_amount` is the smallest payment that skips the hold, in
  `[payment].currency` (default `"EUR"`).
- The notifier sends to the bridge's npub (`bridge_nsec`'s public key) on
  at least one of `[nostr].relays`: sip2nostr only listens there, and
  doesn't publish a NIP-17 DM relay list (kind 10050) for a client to
  find other relays from.

## The payment DM

A NIP-17 private message (kind 14, sealed and gift-wrapped as NIP-59
specifies) from `notifier_npub` to the bridge, whose text is one JSON
object:

```json
{
  "type": "payment_received",
  "provider": "paypal",
  "transaction_id": "61E67681CH3238416",
  "amount": "2.00",
  "currency": "EUR",
  "note": "+49 30 123456",
  "payer_name": "Jane Doe"
}
```

| Field | Required | Meaning |
|---|---|---|
| `type` | yes | Always `"payment_received"`; any other DM is ignored |
| `transaction_id` | yes | The payment service's id for the payment; a payment counts once |
| `amount` | yes | The amount received, as a string with a `.` decimal point (`"2.00"`); a JSON number is accepted too |
| `currency` | yes | Three-letter code; must be `[payment].currency` |
| `note` | yes | The note the payer wrote; read for the caller's phone number |
| `provider`, `payer_name` | no | For your own records; sip2nostr ignores them, and any other field |

Send one DM per completed payment received: sip2nostr has no notion of
pending payments, refunds or reversals, and a DM for one of those must
not use `"payment_received"`. A DM that doesn't count - wrong currency,
too little, no phone number in the note, not JSON - is logged as a
warning with the reason.

`Payment/NostrPaymentListener.cs` checks that the gift wrap's seal and
the message inside it are both by `notifier_npub`, then
`Payment/PaymentMessage.cs` checks the JSON. A `transaction_id` counts
once a day, so a notifier may safely resend a DM it isn't sure arrived.

The listener subscribes to gift wraps for the bridge from two days back
(NIP-59 backdates a gift wrap by up to that much), and acts only on
messages written in the last 10 minutes, by the message's own
`created_at`, and no more than 2 minutes ahead of sip2nostr's clock. The
record of transactions already counted is kept in memory, so without that
limit a restart would count the last two days' payments again; a restart
can still count a payment from its last 10 minutes a second time. A
payment DM that arrives too late, sent while sip2nostr was running, is
logged as a warning: that caller paid without being put through.

A relay that is down at startup, or drops later, is retried in the
background, and the listener subscribes on it within a minute of it
coming back; DMs sent meanwhile arrive then, if they're still recent
enough to count.

## Matching the caller

Every number in the note is normalized like a caller ID
(`docs/caller-allowlist.md`, with a `(0)` such as in `+49 (0)30` dropped),
and matches a caller ID when, after dropping one leading `0` from each,
one ends in the other: `030 123456` matches the caller ID `4930123456`,
and `+49 30 123456` matches `030123456` from a trunk that sends national
numbers. So callers can write their number the way they know it, but it
should stand on its own: digits run together across spaces, so
`030 123456 2 EUR` reads as one number that matches nothing. A number
needs at least 6 digits. Callers with no caller ID can't skip the hold.

`Payment/PaymentGate.cs` is `HoldStage`'s `IHoldSkip`. A payment for a
caller on hold ends their hold; otherwise it is kept for an hour and skips
that caller's next hold, so a caller who paid after being put through, or
whose call dropped, isn't charged twice. Kept payments live in memory and
are lost on restart. A skipped hold still waits for you if you're on
another call (`docs/hold.md`), and a payment that arrives while a caller
only waits for that is kept for their next call.

## Not covered

- No refunds: a payment that arrives after the hold ended on its own is
  kept for the next call, not returned.
- sip2nostr doesn't tell you or the notifier what a payment did; its log
  does.
