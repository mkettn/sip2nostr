using Nostr.Sdk;

namespace Sip2Nostr.Voicemail;

public sealed class FileDeliveryBackend : IVoicemailDeliveryBackend
{
    public bool RequiresPcm => false;

    public Task<(string Content, List<Tag> Tags, string Description, VoicemailContentKind Kind)> BuildContentAsync(VoicemailAudioJob job, CancellationToken ct)
    {
        var content =
            $"🎤 Voicemail from {job.CallerNumber} ({job.DurationSeconds}s) - the call wasn't answered. " +
            "The recording is saved on the bridge.";
        var tags = new List<Tag> { Tag.Parse(["alt", "sip2nostr voicemail notice"]) };
        return Task.FromResult((content, tags, "voicemail notice (file delivery)", VoicemailContentKind.PrivateMessage));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
