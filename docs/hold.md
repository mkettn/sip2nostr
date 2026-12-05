# Call Hold

Callers you don't know can be kept busy while sip2nostr tells you about
them. A held call is answered, `target_npub` gets a Nostr DM naming the
caller, the caller hears a sound file (or silence), and only when the delay
is over does `NosCallSink` ring you over Nostr. Opt-in: `[hold].enabled`
defaults to `false`, and it only applies with `[nostr].enabled = true`.

## Who is held

In order:

1. A blacklisted number is rejected as usual and never held.
2. A number in `[hold].numbers` is always held, even if it is whitelisted.
   With `unlisted = false` and a non-empty whitelist, every entry must also
   be on the whitelist, since a number the whitelist rejects never reaches
   the hold; startup fails otherwise.
3. With `[hold].unlisted = true` (the default), a number on neither list is
   held.

Everything else goes straight to the Nostr ring. `unlisted` changes one
thing about `[callerlist]`: a non-empty whitelist normally rejects every
number not on it, but with `unlisted = true` those callers are held
instead (see `docs/caller-allowlist.md`). Set `unlisted = false` to hold
only `[hold].numbers` and keep the whitelist's deny-by-default.

## Flow

`Sinks/HoldSink.cs` is first in the sink chain (see
`docs/hub-architecture.md`):

1. Decide whether to hold. If not, decline: the call is still ringing and
   `NosCallSink` gets it as usual.
2. Answer the call. Audio can only be played on an answered call, so the
   caller stops hearing ringback here and, with a carrier that bills per
   answered call, the call starts costing here.
3. Queue a DM to `target_npub` (`HoldNoticeJob`, sent by
   `Voicemail/VoicemailSender.cs` like a missed-call notice):
   "Call from 4930... is on hold - ringing you in about 20s."
4. Play the sound for the delay.
5. Decline, so `NosCallSink` rings you. The caller hears silence from here
   until you answer, and `[voicemail]` takes over as usual if you don't.

The hold DM is a heads-up in addition to, not a replacement for, the one
DM per missed call that voicemail sends (`docs/voicemail.md`): a caller who
hangs up during the hold, or a call you don't answer, produces a missed-call
notice (or voicemail) after it. If the hold sound can't be played, the call
skips straight to the Nostr ring.

If nothing takes the call after the Nostr ring (signaling fails, or it
times out with `[voicemail]` off), the held caller stays answered and
silent until they hang up.

## The delay

Either a fixed time or the length of the sound file:

| `delay_seconds` | `sound` | Hold |
|---|---|---|
| unset | set | Plays the file once; its length is the delay |
| set | set | Lasts exactly `delay_seconds`; the file loops, or is cut off |
| set | unset | `delay_seconds` of silence |
| unset | unset | Startup error |

Both are capped at 120 seconds. `sound` takes the formats in
`docs/sound-files.md` and is checked at startup like the other sound files.

## Config

```toml
[hold]
enabled = true
unlisted = true
numbers = ["+491234567890"]
sound = "sounds/hold.opus"
# delay_seconds = 20
```
