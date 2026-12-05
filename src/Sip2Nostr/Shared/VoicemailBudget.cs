namespace Sip2Nostr.Shared;

public static class VoicemailBudget
{
    public const int OpusBitrateBps = 8000;

    public const int OpusResamplerQuality = 5;

    public const int MaxRecordingSeconds = 600;

    public const int MaxRecordingSecondsCeiling = 3600;

    // The rumor's JSON has ~40,960 bytes of padded-length budget after
    // NIP-44's own plaintext cap and the seal layer's overhead - see
    // docs/voicemail.md for the full derivation. A transcript isn't
    // base64-embedded the way inlined audio used to be, so this is a
    // direct UTF-8 byte budget for the transcript text itself, after
    // rumor JSON overhead.
    //
    // 40,000 + the surrounding prose/tags in
    // TranscribedTextDeliveryBackend (~92 bytes) + rumor JSON overhead
    // (~352 bytes) leaves only ~500 bytes of headroom under the 40,960
    // bucket. Widening the prose prefix or adding tags there needs this
    // constant revisited, not just assumed to still fit.
    public const int MaxTranscriptBytes = 40_000;
}
