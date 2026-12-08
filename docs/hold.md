# Call Hold

A caller on neither `[callerlist]` list can be kept busy while sip2nostr
tells you about them. The call is answered, `target_npub` gets a Nostr DM
naming the caller, the caller hears a sound file (or silence), and only
when the delay is over does `NosCallStage` ring you. Opt-in:
`[hold].enabled` defaults to `false`, and it only applies with
`[nostr].enabled = true`.

Blacklisted callers are still rejected, whitelisted callers go straight to
the ring, and with a non-empty whitelist every other caller is held
instead of rejected (see `docs/caller-allowlist.md`).

## Flow

`Stages/HoldStage.cs` is first in the pipeline (see
`docs/pipeline.md`):

1. A caller who isn't unlisted is passed straight on, so `NosCallStage`
   gets the still-ringing call as usual.
2. Otherwise the call is answered - audio can only be played on an
   answered call, so ringback stops here and a per-answered-call carrier
   starts billing.
3. A DM goes to `target_npub` (`HoldNoticeJob`, sent by
   `Voicemail/VoicemailSender.cs`): "Call from 4930... is on hold -
   ringing you in about 20s."
4. The sound plays for the delay, then the stage continues and
   `NosCallStage` rings you. The caller hears silence until you answer;
   `[voicemail]` takes over as usual if you don't, and if nothing does
   the caller stays answered and silent until they hang up.

A caller who hangs up during the hold ends the call without ringing you.
The hold DM is a heads-up on top of voicemail's one DM per missed call
(`docs/voicemail.md`). If the sound can't be played or the call can't be
answered, it goes straight to the Nostr ring: a call that can't be
answered gives `NosCallStage`'s own `AnswerAsync` the same outcome, which
ends the call properly, and a call already answered must not be ended here,
because the pipeline would hang it up without ever ringing you.

The stage classifies callers with its own `CallerListGate` that never
rejects and logs nothing: `SipCallSource`'s gate has already rejected
blacklisted callers and logged every call's verdict.

## Skipping the hold

`HoldStage` can take an `IHoldSkip` (`Stages/IHoldSkip.cs`) that ends a
call's hold early: once it says so, the delay is over and `NosCallStage`
rings you straight away, still waiting for you if you're on another call
(below). The check is cancelled as soon as the delay is over, or the
caller hangs up, so it never ends the wait for a busy callee. If the
check fails, the warning is logged and the hold lasts its full delay.
With `[payment].enabled`, a caller skips the hold by paying for it
(`docs/payment.md`).

## When you're on another call

With `[sip].max_concurrent_calls` above 1, a caller can come in while you're
already talking to someone. If the hold delay ends while you are, the
caller stays on hold - the sound keeps looping, or silence continues -
until that other call ends, and then `NosCallStage` rings you for the held
caller. A caller who rings in meanwhile can't get ahead of them; see
`docs/pipeline.md`'s "Several callers, one callee". The hold DM's "ringing
you in about 20s" doesn't account for that extra wait.

## The delay

| `delay_seconds` | `sound` | Hold |
|---|---|---|
| unset | set | Plays the file once; its length is the delay |
| set | set | Lasts `delay_seconds`; the file loops or is cut off |
| set | unset | `delay_seconds` of silence |
| unset | unset | Startup error |

Capped at 120 seconds; `sound` is checked at startup (`docs/sound-files.md`).
These checks only run when the hold stage is actually in the pipeline
(`AppConfig.HoldActive`: `[hold].enabled` and `[nostr].enabled`), so a
`[hold]` section is never validated while it is inert.
