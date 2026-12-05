namespace Sip2Nostr.Pipeline;

public sealed record RtpAudioFrame(byte[] Payload, uint Timestamp, int MarkerBit, int PayloadType);
