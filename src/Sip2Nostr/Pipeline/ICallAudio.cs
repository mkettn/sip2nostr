namespace Sip2Nostr.Pipeline;

// Bidirectional RTP audio for one call - see RtpAudioFrame for why RTP,
// not PCM, is the pipeline's fixed exchange format for relayed audio.
public interface ICallAudio
{
    event Action<RtpAudioFrame> OnAudioReceived;

    // Relay an RTP frame exactly as received elsewhere (raw bridging).
    void Send(RtpAudioFrame frame);

    // Send one codec-encoded sample generated locally - matches
    // AudioExtrasSource.OnAudioSourceEncodedSample's signature, see
    // docs/pipeline.md for why.
    void SendEncodedSample(uint durationRtpUnits, byte[] sample);
}
