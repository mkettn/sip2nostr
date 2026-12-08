# Paying to Skip the Hold

A caller on hold (`docs/hold.md`) can send money with PayPal to be put
through straight away. sip2nostr learns about the payment from PayPal's
Instant Payment Notification (IPN), and if the note on the payment holds
the caller's phone number, their hold ends and `NosCallStage` rings you.
Opt-in: `[paypal].enabled` defaults to `false`, and it only applies while
the hold does (`[hold].enabled` and `[nostr].enabled`).

sip2nostr plays nothing extra for this: tell callers how to pay in your
`[hold].sound`, e.g. "To be put through now, send 2 euros with PayPal to
me@example.com and write your phone number in the note." A hold whose
length is the sound's own (`delay_seconds` unset) ends when the
instructions do, so give `delay_seconds` enough time to pay as well.

## Setting it up

1. Turn IPN on in your PayPal account's settings with your notification
   URL, e.g. `https://example.com/paypal/ipn/`.
2. Forward that URL to `[paypal].listen` with a reverse proxy.
   sip2nostr itself only listens on plain HTTP
   (`http://127.0.0.1:8089/paypal/ipn/` by default), so the proxy is
   where HTTPS ends.
3. Set `[paypal].receiver_email` to the account's email address and
   `[paypal].min_amount` to the smallest payment that skips the hold, in
   `[paypal].currency` (default `"EUR"`). `[paypal].sandbox = true` checks
   notifications with PayPal's sandbox instead, for testing with sandbox
   accounts.

A `listen` address that can't be listened on is a startup error.

## Which payments count

`Payment/PayPalIpnListener.cs` posts every notification back to PayPal
unchanged (`cmd=_notify-validate`) before answering it, and only a
message PayPal answers `VERIFIED` is looked at. Anyone who finds the URL
can post to it, so this check is what keeps a made-up notification from
skipping a hold. PayPal stops resending a notification once it gets a
`200`, so that only goes out once PayPal has answered `VERIFIED` or
`INVALID`; if PayPal can't be reached, the body can't be read, or
sip2nostr is shutting down, the answer is `500` and PayPal resends it
later. At most 16 notifications are handled at once; more get `503`.
`Payment/PayPalIpn.cs` then requires all of:

- `payment_status` is `Completed` - a pending payment counts once PayPal
  sends its completion;
- `receiver_email` is `[paypal].receiver_email`, ignoring case;
- `mc_currency` is `[paypal].currency` and `mc_gross` is at least
  `[paypal].min_amount`;
- the note holds a phone number of at least 6 digits. PayPal documents
  the note as `memo`, and newer messages also carry `transaction_subject`
  ("a note or memo"); which one a payment sent from the PayPal app fills
  isn't documented, so both are read.

A payment is used once: PayPal resends a notification for up to four
days until it sees the `200`, so a notification with the same `txn_id`
and `payment_status` as an earlier one (or, without a `txn_id`, the same
`ipn_track_id`; one with neither is never deduped) is ignored for five
days. That record is kept in memory, so a resend after a restart counts
again. The listener closes the connection after every answer.

## Matching the caller

Every number in the note is normalized like a caller ID
(`docs/caller-allowlist.md`, with a `(0)` such as in `+49 (0)30` dropped),
and matches a caller ID when, after dropping one leading `0` from each,
one ends in the other: `030 123456` matches the caller ID `4930123456`,
and `+49 30 123456` matches `030123456` from a trunk that sends national
numbers. So callers can write their number the way they know it, but
it should stand on its own: digits run together across spaces, so
`030 123456 2 EUR` reads as one number that matches nothing. Callers with
no caller ID can't skip the hold.

`Payment/PaymentGate.cs` is `HoldStage`'s `IHoldSkip`. A payment for a
caller on hold ends their hold; otherwise it is kept for an hour and skips
that caller's next hold, so a caller who paid after being put through, or
whose call dropped, isn't charged twice. Kept payments live in memory and
are lost on restart. A skipped hold still waits for you if you're on
another call (`docs/hold.md`).

## The payment DM

Every notification PayPal confirms for `[paypal].receiver_email` - a
payment that counted or not, a refund or reversal, and each later status
of one, such as `Pending` and then `Completed` - is sent to `target_npub`
as a NIP-17 DM whose text is one JSON object (`Payment/PaymentNotice.cs`),
for a script or bot to read. Notifications for other accounts are only
logged: anyone can point their own PayPal transactions' notifications at
your URL, and PayPal confirms those too.

```json
{
  "type": "paypal_payment",
  "transaction_id": "61E67681CH3238416",
  "transaction_type": "send_money",
  "status": "Completed",
  "amount": "2.00",
  "currency": "EUR",
  "payer_name": "Jane Doe",
  "payer_email": "jane@example.com",
  "note": "+49 30 123456",
  "received_at": "2026-12-08T10:00:00.1234567+00:00",
  "outcome": "hold_skipped",
  "phone_numbers": ["4930123456"],
  "call_id": "6f1c...",
  "caller_number": "4930123456"
}
```

| Field | Meaning |
|---|---|
| `type` | Always `paypal_payment` |
| `transaction_id`, `transaction_type`, `status` | PayPal's `txn_id`, `txn_type` and `payment_status` |
| `parent_transaction_id`, `reason_code` | `parent_txn_id` and `reason_code`: for a refund or reversal, the payment it undoes and why |
| `amount`, `currency` | `mc_gross` and `mc_currency`, as PayPal sent them |
| `payer_name`, `payer_email` | `first_name` `last_name` and `payer_email` |
| `note`, `transaction_subject` | `memo` and `transaction_subject`, both read for phone numbers |
| `received_at` | When the notification reached sip2nostr, in UTC |
| `outcome` | `hold_skipped`, `kept_for_next_call` or `not_counted` |
| `reason` | Why it didn't count; only with `not_counted` |
| `phone_numbers` | The normalized numbers in `note` and `transaction_subject`; not with `not_counted` |
| `call_id`, `caller_number` | The call whose hold it skipped; only with `hold_skipped` |

A field PayPal left empty is left out, `transaction_id` included. The DM
carries an `alt` tag, so a client that shows it as plain text still says
what it is. Like the other notices (`docs/voicemail.md`), it is sent
once: if no relay takes it, it is logged and lost, and your PayPal
account remains the record of what was paid.

## Not covered

- No refunds: a payment that arrives after the hold ended on its own is
  kept for the next call, not returned, and a refund or reversal never
  takes back a skip.
- IPN is PayPal's older notification service. This hasn't been tried
  against a live or sandbox PayPal account yet, so whether a note typed
  in today's PayPal app reaches `memo` or `transaction_subject` is
  unconfirmed.
