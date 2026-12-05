namespace Sip2Nostr.Shared;

// SoundFileResolver always resolves to raw 8 kHz mono 16-bit PCM, so a
// file's length in bytes is its playing time.
public static class HoldDelay
{
    public static TimeSpan OfSoundFile(string resolvedPcmPath) =>
        TimeSpan.FromSeconds(new FileInfo(resolvedPcmPath).Length / 16000.0);
}
