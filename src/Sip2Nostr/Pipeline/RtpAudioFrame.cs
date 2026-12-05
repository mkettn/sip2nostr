namespace Sip2Nostr.Pipeline;

// One RTP audio payload, exchanged unchanged between the SIP leg and a
// stage - the pipeline's fixed wire format. Carries just enough of
// RTPPacket's header to be resent as-is via RTPSession.SendRtpRaw. Both
// ends of a bridge must agree on the codec (see Call.AudioFormat) for
// PayloadType to mean the same thing on the receiving side; a stage that
// needs PCM decodes/encodes itself - the pipeline never touches sample
// data.
public sealed record RtpAudioFrame(byte[] Payload, uint Timestamp, int MarkerBit, int PayloadType);
