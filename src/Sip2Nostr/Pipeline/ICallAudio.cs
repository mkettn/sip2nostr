namespace Sip2Nostr.Pipeline;

public interface ICallAudio
{
    event Action<RtpAudioFrame> OnAudioReceived;

    // Relay an RTP frame exactly as received elsewhere (raw bridging).
    void Send(RtpAudioFrame frame);

    void SendEncodedSample(uint durationRtpUnits, byte[] sample);
}
