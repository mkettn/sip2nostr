namespace Sip2Nostr.Pipeline;

public interface ICallAudio
{
    event Action<RtpAudioFrame> OnAudioReceived;

    void Send(RtpAudioFrame frame);

    void SendEncodedSample(uint durationRtpUnits, byte[] sample);
}
