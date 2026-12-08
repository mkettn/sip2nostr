# Call pipeline

sip2nostr splits "how a call reaches sip2nostr" from "what sip2nostr does
with it": `SipCallSource` produces calls, and a `CallPipeline` built once
from config runs each incoming call through its stages in order.

```
 SipCallSource          produces ringing Calls, up to max_concurrent_calls
      │
      ▼
 CallPipeline           runs the stages in order until one is Done,
      │                 then hangs the call up
      ▼
 stages                 HoldStage → NosCallStage → VoicemailStage,
                        or LocalTestAudioStage alone
```

- **`SipCallSource`** (`Sip/SipCallSource.cs`) owns SIP registration,
  transport, and answering the INVITE once a stage asks it to. It hands
  each call to the handler given to `StartAsync` and counts it against
  `[sip].max_concurrent_calls` (default 1) until the returned task
  completes; see `docs/receiving-calls.md`.
- **`Call`** (`Pipeline/Call.cs`) is the SIP-agnostic handle a stage
  works with: a call-id, the caller's number, an `ICallAudio`, a way to
  answer, a way to hang up, and a task that completes when the call ends. A
  `Call` arrives *ringing*: nothing is answered until a stage calls
  `AnswerAsync`, so a stage has to answer before it can bridge or record
  anything - see "Who answers, and when" below.
- **`ICallAudio`** (`Pipeline/ICallAudio.cs`) has two send paths. `Send(RtpAudioFrame
  frame)` relays an RTP payload plus just enough header (timestamp, marker
  bit, payload type) to resend it unchanged elsewhere - the pipeline's fixed
  exchange format for relayed audio, see "Why RTP, not PCM" below.
  `SendEncodedSample(uint durationRtpUnits, byte[] sample)` is for a stage
  that generates audio instead of relaying it (a greeting, a tone): it
  matches SIPSorcery's own `AudioExtrasSource.OnAudioSourceEncodedSample`
  signature exactly, so that off-the-shelf player can be wired straight
  into it rather than a stage reimplementing RTP timestamp/pacing itself.
  `Sip/RtpSessionCallAudio.cs` adapts both to sipsorcery's `RTPSession`
  (used for both the SIP leg and, in `NosCallStage`, the WebRTC leg -
  `RTCPeerConnection` is itself an `RTPSession` subclass): `Send` relays
  `OnRtpPacketReceived` payloads unchanged via `SendRtpRaw` - no decode/
  encode - while `SendEncodedSample` is a straight passthrough to
  `RTPSession.SendAudio`. `Call.AudioFormat` carries the codec those
  frames are encoded with, for the stages that need actual PCM samples
  (`VoicemailStage`, `LocalTestAudioStage`) or need to negotiate a matching
  format on another leg (`NosCallStage`).
- **Stages** (`Stages/`) implement `ICallStage` (`Pipeline/ICallStage.cs`):
  `RunAsync(Call, CancellationToken)` returns `StageResult.Done` when the
  stage dealt with the call (bridged it until hangup, recorded a
  voicemail, or found the caller gone), so no later stage runs.
  `StageResult.Continue` passes the call on (e.g. `NosCallStage`'s ring
  timeout elapsed) - still ringing, unless this or an earlier stage
  answered it (see below).
- **`CallPipeline`** (`Pipeline/CallPipeline.cs`) runs the stages for each
  call and hangs the call up afterwards, whatever happened. It never
  answers a call itself. If every stage continues, the call is left
  ringing until the caller hangs up.

## Building the pipeline

`CallPipeline.Build` picks the stages from config, once, at startup:

- `[nostr].enabled = true` → `HoldStage` first if `[hold].enabled` (see
  `docs/hold.md`; with `[payment].enabled`, `Payment/PaymentGate.cs` can
  end its hold early, see `docs/payment.md`), then `NosCallStage`, then
  (if `[voicemail].enabled`) `VoicemailStage`. `NosCallStage` only
  applies a ring timeout when voicemail is enabled - otherwise it rings
  until the caller hangs up - so it takes that as a plain `int?` rather
  than a `VoicemailConfig` reference, meaning it doesn't need to know
  voicemail exists as a concept, only how long to wait before giving up.
- `[nostr].enabled = false` → `LocalTestAudioStage` only. This is a
  dev/testing path (see `docs/receiving-calls.md`), never combined with
  the others.

Each stage only receives the config it actually needs; none of them checks
`nostrConfig.Enabled` or `voicemailConfig.Enabled` itself, since whether a
stage is in the pipeline already encodes that.

## Who answers, and when

The caller should hear their phone ring for as long as nothing has picked
up, so the source deliberately does *not* answer before handing the call
over: it sends `180 Ringing` (sipsorcery's `SIPUserAgent.AcceptCall` does
this itself, along with `100 Trying`) and holds the `INVITE` transaction
open. The `200 OK` goes out only when a stage calls `Call.AnswerAsync`,
which is the point at which something is genuinely ready to take the
call:

- `HoldStage` answers a call it holds, before `NosCallStage` has rung
  anything, so it can play the hold sound. It then continues, and the
  later stages see a call that is already answered.
- `NosCallStage` answers when a real WebRTC answer comes back over Nostr -
  not when it sends the offer. A call it passes on at ring timeout was
  therefore never answered, and `VoicemailStage` inherits a call that's
  still ringing.
- `VoicemailStage` answers immediately before playing the greeting/tone,
  so the caller hears ringback right up to the point the answering
  machine picks up.
- `LocalTestAudioStage` answers straight away - there's no ring/answer
  decision to make on a dev/test path.

`AnswerAsync` answers at most once per call and hands every stage the same
outcome, so a call passed down the pipeline can't end up with two `200 OK`
attempts. It returns `false` when the call can no longer be answered -
the caller gave up while it was ringing, or the source's answer failed -
which is why a stage checks it rather than assuming audio is flowing.

A ringing call ends differently from a connected one, and the source has
to watch for both: a caller who gives up mid-ring sends `CANCEL` on the
pending `INVITE` rather than `BYE` on a dialogue, and sipsorcery expires
an `INVITE` left ringing for `SIPTimings.MAX_RING_TIME` (3 minutes), past
which the call can no longer be answered at all. `SipCallSource`
completes `Call.WhenRemoteHungUp` for either, so a stage waiting on a
Nostr answer stops on its own instead of ringing into a dead
transaction. For the same reason `Call.HangupAsync` turns an unanswered
call down on its `INVITE` transaction instead of sending `BYE`, which
only applies to an established dialogue.

## Several callers, one callee

Each call runs through the pipeline on its own, so with
`[sip].max_concurrent_calls` above 1 several calls can be in the stages at
once. The callee, though, is one person on one NosCall device, so only
one call at a time rings or talks to them. `Pipeline/CalleeLine.cs` is that
one line, shared by every call's stages (`CallPipeline.Build` creates it):

- `NosCallStage` takes the line before it rings and releases it when it
  returns, whether the call was bridged, declined or timed out. A call that
  arrives while the line is taken keeps ringing until it's free. That wait
  counts toward `ring_timeout_seconds`, so with `[voicemail]` enabled a
  caller still reaches voicemail on time while you're on another call.
- `HoldStage` takes the line once the hold delay is over. While the line is
  taken the caller stays on hold, still hearing the hold sound, and is rung
  as a new Nostr call as soon as the other call ends. Because the held call
  owns the line from then on, a caller who rings in between can't overtake
  it.

A call that ends while it holds the line releases it, so the next waiting
call gets it. Which waiting call goes first, when more than one is waiting,
isn't guaranteed.

## Why RTP, not PCM, is the pipeline's exchange format

`ICallAudio` relays `RtpAudioFrame`s - RTP payload bytes plus enough
header (timestamp, marker bit, payload type) to resend unchanged - rather
than decoded PCM samples. Both legs are RTP-shaped underneath (SIP's
`RTPSession`, WebRTC's `RTCPeerConnection`, itself an `RTPSession`
subclass), so relaying RTP frames directly keeps
`NosCallStage`'s SIP↔WebRTC bridge a zero-cost raw relay: both legs are
restricted to the same negotiated codec (`Call.AudioFormat`), so payloads
forward byte-for-byte with no decode/re-encode step.

A stage that needs PCM decodes/encodes at its own boundary instead of
the pipeline doing it for every call regardless of need. `VoicemailStage` and
`LocalTestAudioStage` work this way: recording decodes each
frame via `SIPSorcery.Media.AudioEncoder.DecodeAudio` against
`Call.AudioFormat`, and playback (a greeting, a tone, a looped sound
file) uses SIPSorcery's own `AudioExtrasSource`, wired into
`ICallAudio.SendEncodedSample`, so that off-the-shelf player manages RTP
timestamp/pacing rather than either stage reimplementing it.
