# Call Hold

A caller on neither `[callerlist]` list can be kept busy while sip2nostr
tells you about them. The call is answered, `target_npub` gets a Nostr DM
naming the caller, the caller hears a sound file (or silence), and only
when the delay is over does `NosCallSink` ring you. Opt-in:
`[hold].enabled` defaults to `false`, and it only applies with
`[nostr].enabled = true`.

Blacklisted callers are still rejected, whitelisted callers go straight to
the ring, and with a non-empty whitelist every other caller is held
instead of rejected (see `docs/caller-allowlist.md`).

## Flow

`Sinks/HoldSink.cs` is first in the sink chain (see
`docs/hub-architecture.md`):

1. A caller who isn't unlisted is declined, so `NosCallSink` gets the
   still-ringing call as usual.
2. Otherwise the call is answered - audio can only be played on an
   answered call, so ringback stops here and a per-answered-call carrier
   starts billing.
3. A DM goes to `target_npub` (`HoldNoticeJob`, sent by
   `Voicemail/VoicemailSender.cs`): "Call from 4930... is on hold -
   ringing you in about 20s."
4. The sound plays for the delay, then the sink declines and
   `NosCallSink` rings you. The caller hears silence until you answer;
   `[voicemail]` takes over as usual if you don't, and if nothing does
   the caller stays answered and silent until they hang up.

A caller who hangs up during the hold ends the call without ringing you.
The hold DM is a heads-up on top of voicemail's one DM per missed call
(`docs/voicemail.md`), so a missed call still gets its own notice. If the
sound can't be played, the call goes straight to the Nostr ring.

## The delay

| `delay_seconds` | `sound` | Hold |
|---|---|---|
| unset | set | Plays the file once; its length is the delay |
| set | set | Lasts `delay_seconds`; the file loops or is cut off |
| set | unset | `delay_seconds` of silence |
| unset | unset | Startup error |

Both are capped at 120 seconds. `sound` is checked at startup like the
other sound files (`docs/sound-files.md`).
