# Hub Architecture

sip2nostr splits "how a call reaches sip2nostr" from "what sip2nostr does
with it": `SipCallSource` produces calls, `CallHub` runs each one through
a fixed route of sinks, and each sink decides what happens to the call.

```
 SipCallSource          produces ringing Calls, one at a time
      │
      ▼
 CallHub                runs the route, then hangs the call up
      │
      ▼
 route (Program.cs)     HoldSink → NosCallSink → VoicemailSink,
                        or LocalTestAudioSink alone
```

- **`SipCallSource`** (`Sip/SipCallSource.cs`) owns SIP registration,
  transport, and answering the INVITE once a sink asks it to. It carries
  one call at a time: it hands a call to the handler given to
  `StartAsync` and treats the line as busy until the returned task
  completes.
- **`Call`** (`Hub/Call.cs`) is the source-agnostic handle a sink works
  with: a call-id, the caller's number, an `ICallAudio`, a way to answer,
  a way to hang up, and a task that completes when the call ends. A
  `Call` arrives *ringing*: nothing is answered until a sink calls
  `AnswerAsync`, so a sink has to answer before it can bridge or record
  anything - see "Who answers, and when" below.
- **`ICallAudio`** (`Hub/ICallAudio.cs`) has two send paths. `Send(RtpAudioFrame
  frame)` relays an RTP payload plus just enough header (timestamp, marker
  bit, payload type) to resend it unchanged elsewhere - the hub's fixed
  exchange format for relayed audio, see "Why RTP, not PCM" below.
  `SendEncodedSample(uint durationRtpUnits, byte[] sample)` is for a sink
  that generates audio instead of relaying it (a greeting, a tone): it
  matches SIPSorcery's own `AudioExtrasSource.OnAudioSourceEncodedSample`
  signature exactly, so that off-the-shelf player can be wired straight
  into it rather than a sink reimplementing RTP timestamp/pacing itself.
  `Sip/RtpSessionCallAudio.cs` adapts both to sipsorcery's `RTPSession`
  (used for both the SIP leg and, in `NosCallSink`, the WebRTC leg -
  `RTCPeerConnection` is itself an `RTPSession` subclass): `Send` relays
  `OnRtpPacketReceived` payloads unchanged via `SendRtpRaw` - no decode/
  encode - while `SendEncodedSample` is a straight passthrough to
  `RTPSession.SendAudio`. `Call.AudioFormat` carries the codec those
  frames are encoded with, for the sinks that need actual PCM samples
  (`VoicemailSink`, `LocalTestAudioSink`) or need to negotiate a matching
  format on another leg (`NosCallSink`).
- **Sinks** (`Sinks/`) each have a `TryHandleAsync(Call, CancellationToken)`
  returning `true` when they handled the call end to end (bridged it until
  hangup, or recorded a voicemail), so nothing after them on the route
  runs. `false` means they declined (e.g. `NosCallSink`'s ring timeout
  elapsed) and the next sink on the route gets the call - still ringing,
  unless an earlier sink answered it (see below).
- **`CallHub`** (`Hub/CallHub.cs`) runs the route for each call and hangs
  the call up afterwards, whatever happened. It never answers a call
  itself. If the route declines, the call is left ringing until the
  caller hangs up.

## Route wiring

`Program.cs` builds the route from config, once, at startup:

- `[nostr].enabled = true` → `HoldSink` first if `[hold].enabled` (see
  `docs/hold.md`), then `NosCallSink`, then (if `[voicemail].enabled`)
  `VoicemailSink`. `NosCallSink` only applies a ring timeout when
  voicemail is enabled - otherwise it rings until the caller hangs up - so
  it takes that as a plain `int?` rather than a `VoicemailConfig`
  reference, meaning it doesn't need to know voicemail exists as a
  concept, only how long to wait before giving up.
- `[nostr].enabled = false` → `LocalTestAudioSink` only. This is a
  dev/testing path (see `docs/receiving-calls.md`), never combined with
  the others.

Each sink only receives the config it actually needs; none of them checks
`nostrConfig.Enabled` or `voicemailConfig.Enabled` itself, since whether a
sink is on the route already encodes that.

## Who answers, and when

The caller should hear their phone ring for as long as nothing has picked
up, so the source deliberately does *not* answer before handing the call
over: it sends `180 Ringing` (sipsorcery's `SIPUserAgent.AcceptCall` does
this itself, along with `100 Trying`) and holds the `INVITE` transaction
open. The `200 OK` goes out only when a sink calls `Call.AnswerAsync`,
which is the point at which something is genuinely ready to take the
call:

- `HoldSink` answers a call it holds, before `NosCallSink` has rung
  anything, so it can play the hold sound. It then declines, and the
  later sinks see a call that is already answered.
- `NosCallSink` answers when a real WebRTC answer comes back over Nostr -
  not when it sends the offer. A call it declines on ring timeout was
  therefore never answered, and `VoicemailSink` inherits a call that's
  still ringing.
- `VoicemailSink` answers immediately before playing the greeting/tone,
  so the caller hears ringback right up to the point the answering
  machine picks up.
- `LocalTestAudioSink` answers straight away - there's no ring/answer
  decision to make on a dev/test path.

`AnswerAsync` answers at most once per call and hands every sink the same
outcome, so a call passed down the route can't end up with two `200 OK`
attempts. It returns `false` when the call can no longer be answered -
the caller gave up while it was ringing, or the source's answer failed -
which is why a sink checks it rather than assuming audio is flowing.

A ringing call ends differently from a connected one, and the source has
to watch for both: a caller who gives up mid-ring sends `CANCEL` on the
pending `INVITE` rather than `BYE` on a dialogue, and sipsorcery expires
an `INVITE` left ringing for `SIPTimings.MAX_RING_TIME` (3 minutes), past
which the call can no longer be answered at all. `SipCallSource`
completes `Call.WhenRemoteHungUp` for either, so a sink waiting on a
Nostr answer stops on its own instead of ringing into a dead
transaction. For the same reason `Call.HangupAsync` turns an unanswered
call down on its `INVITE` transaction instead of sending `BYE`, which
only applies to an established dialogue.

## Why RTP, not PCM, is the hub's exchange format

`ICallAudio` relays `RtpAudioFrame`s - RTP payload bytes plus enough
header (timestamp, marker bit, payload type) to resend unchanged - rather
than decoded PCM samples. Both legs are RTP-shaped underneath (SIP's `RTPSession`, WebRTC's `RTCPeerConnection`, itself an
`RTPSession` subclass), so relaying RTP frames directly keeps
`NosCallSink`'s SIP↔WebRTC bridge a zero-cost raw relay: both legs are
restricted to the same negotiated codec (`Call.AudioFormat`), so payloads
forward byte-for-byte with no decode/re-encode step.

A sink that needs PCM decodes/encodes at its own boundary instead of
the hub doing it for every call regardless of need. `VoicemailSink` and
`LocalTestAudioSink` work this way: recording decodes each
frame via `SIPSorcery.Media.AudioEncoder.DecodeAudio` against
`Call.AudioFormat`, and playback (a greeting, a tone, a looped sound
file) uses SIPSorcery's own `AudioExtrasSource`, wired into
`ICallAudio.SendEncodedSample`, so that off-the-shelf player manages RTP
timestamp/pacing rather than either sink reimplementing it.
