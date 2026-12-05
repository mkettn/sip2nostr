using Sip2Nostr.Config;

namespace Sip2Nostr.Shared;

// Raw 8 kHz mono 16-bit PCM, the format SoundFileResolver always resolves
// to - so a resolved file's length in bytes is its playing time.
public static class HoldDelay
{
    private const int BytesPerSecond = 8000 * sizeof(short);

    public static TimeSpan OfSoundFile(string resolvedPcmPath) =>
        TimeSpan.FromSeconds(new FileInfo(resolvedPcmPath).Length / (double)BytesPerSecond);

    public static bool IsWithinLimit(TimeSpan delay) =>
        delay > TimeSpan.Zero && delay <= TimeSpan.FromSeconds(HoldConfig.MaxDelaySeconds);
}
