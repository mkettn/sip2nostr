namespace Sip2Nostr.Voicemail;

public sealed record VoicemailAudioJob(
    string OpusPath,
    short[] Samples,
    int SampleRate,
    int DurationSeconds,
    string CallerNumber,
    string CallId) : SendJob(CallId, CallerNumber);
