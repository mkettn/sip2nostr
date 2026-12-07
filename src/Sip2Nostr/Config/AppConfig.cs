using Tomlyn.Serialization;

namespace Sip2Nostr.Config;

// Every `required` property below also carries `[TomlRequired]` - C#'s
// `required` is a compile-time-only signal to callers who construct an
// AppConfig directly (nobody does; Tomlyn deserializes it via reflection,
// bypassing that check entirely). Without `[TomlRequired]`, a missing key
// deserializes to a silent null instead of failing, and ConfigLoader
// dereferencing it crashes with a NullReferenceException - confirmed by
// testing directly against Tomlyn 2.10.1. `[TomlRequired]` makes Tomlyn
// itself throw a clear TomlException (already caught and wrapped by
// ConfigLoader.Load) for a missing key, before any of that.
//
// `required`/`[TomlRequired]` is only for a value every config needs
// regardless of which features are turned on - [sip] is the only
// genuine example of that here. A value that's only needed when
// some other setting enables it (NostrConfig's own bridge_nsec/
// target_npub/relays, needed only when [nostr].enabled) is deliberately
// NOT required at this level - it gets a normal optional/defaulted
// property instead, with ConfigLoader.Validate enforcing the dependency
// at runtime, conditioned on the setting that creates it. Marking it
// required here instead would force it to be present even in a config
// that never uses it.
public sealed class AppConfig
{
    [property: TomlIgnore]
    public string ConfigDirectory { get; set; } = Directory.GetCurrentDirectory();

    [property: TomlPropertyName("sip")]
    [property: TomlRequired]
    public required SipConfig Sip { get; init; }

    [property: TomlPropertyName("dns")]
    public DnsConfig Dns { get; init; } = new();

    [property: TomlPropertyName("nostr")]
    [property: TomlRequired]
    public required NostrConfig Nostr { get; init; }

    [property: TomlPropertyName("webrtc")]
    public WebRtcConfig WebRtc { get; init; } = new();

    [property: TomlPropertyName("logging")]
    public LoggingConfig Logging { get; init; } = new();

    [property: TomlPropertyName("callerlist")]
    public CallerListConfig CallerList { get; init; } = new();

    [property: TomlPropertyName("voicemail")]
    public VoicemailConfig Voicemail { get; init; } = new();

    [property: TomlPropertyName("hold")]
    public HoldConfig Hold { get; init; } = new();

    [property: TomlPropertyName("paypal")]
    public PayPalConfig PayPal { get; init; } = new();

    [property: TomlIgnore]
    public bool HoldActive => Nostr.Enabled && Hold.Enabled;

    [property: TomlIgnore]
    public bool PayPalActive => HoldActive && PayPal.Enabled;
}

public sealed class SipConfig
{
    [property: TomlPropertyName("provider_host")]
    [property: TomlRequired]
    public required string ProviderHost { get; init; }

    [property: TomlPropertyName("username")]
    [property: TomlRequired]
    public required string Username { get; init; }

    [property: TomlPropertyName("password")]
    [property: TomlRequired]
    public required string Password { get; init; }

    [property: TomlPropertyName("contact_host")]
    public string? ContactHost { get; init; }

    [property: TomlPropertyName("test_sound")]
    public string? TestSound { get; init; }

    [property: TomlPropertyName("max_concurrent_calls")]
    public int MaxConcurrentCalls { get; init; } = 1;
}

// Falls back to the system resolver unless enabled = true - see
// docs/receiving-calls.md.
public sealed class DnsConfig
{
    [property: TomlPropertyName("enabled")]
    public bool Enabled { get; init; } = false;

    // Nameservers DnsClient.NET's LookupClient may query - picked among
    // them per request, not a strict primary/fallback order. Format:
    // "ip", "ip:port", or "[ipv6]:port". Only required when enabled is
    // true; ConfigLoader.Validate enforces that.
    [property: TomlPropertyName("resolvers")]
    public List<string> Resolvers { get; init; } = [];

    [property: TomlPropertyName("timeout_ms")]
    public int TimeoutMs { get; init; } = 2000;
}

public sealed class NostrConfig
{
    [property: TomlPropertyName("enabled")]
    public bool Enabled { get; init; } = true;

    [property: TomlPropertyName("relays")]
    public List<string> Relays { get; init; } = [];

    [property: TomlPropertyName("bridge_nsec")]
    public string? BridgeNsec { get; init; }

    [property: TomlPropertyName("target_npub")]
    public string? TargetNpub { get; init; }
}

public sealed class WebRtcConfig
{
    [property: TomlPropertyName("stun_servers")]
    public List<string> StunServers { get; init; } = [];

    [property: TomlPropertyName("turn_server")]
    public string? TurnServer { get; init; }

    [property: TomlPropertyName("connection_loss_grace_seconds")]
    public int ConnectionLossGraceSeconds { get; init; } = 15;
}

public sealed class LoggingConfig
{
    // Optional: write each process run to its own log file, independent of
    // whatever the console shows - see FileLevel below for how loud that
    // file is by default.
    [property: TomlPropertyName("file")]
    public string? File { get; init; }

    // A Serilog LogEventLevel name (case-insensitive): "verbose", "debug",
    // "information", "warning", "error", or "fatal" - checked against the
    // real enum by ConfigLoader.Validate, so a typo fails at startup
    // rather than silently falling back to this default. "warning" here,
    // not Serilog's own "information" default: a bridge running
    // unattended should be quiet unless something's actually wrong: turn
    // it down to "information"/"debug" when troubleshooting. Console-only
    // - see FileLevel for the file sink's own, independent level.
    [property: TomlPropertyName("console_level")]
    public string ConsoleLevel { get; init; } = "warning";

    // The file sink's own minimum level - same Serilog level names as
    // ConsoleLevel, validated the same way, but independent of it and
    // File above only consumes it when File is actually set. Defaults to
    // "information", louder than ConsoleLevel's own "warning" default,
    // because a fresh timestamped log per run exists specifically for
    // after-the-fact troubleshooting: by the time you're reaching for it,
    // the run that misbehaved is already over, so it shouldn't come up
    // empty just because the console was left quiet at the time.
    [property: TomlPropertyName("file_level")]
    public string FileLevel { get; init; } = "information";

    // Separate from ConsoleLevel/FileLevel on purpose: those gate
    // Serilog's own log events, while this gates exactly one plain
    // Console.WriteLine - the "sip2nostr running, press Ctrl+C to exit"
    // line - that was never a log event a level could suppress in the
    // first place. A human watching a foreground terminal still gets that
    // one confirmation by default even at console_level = "warning";
    // console_quiet = true is for a supervised/scripted run (systemd, a
    // service manager) where nothing should print to stdout absent a real
    // problem.
    [property: TomlPropertyName("console_quiet")]
    public bool ConsoleQuiet { get; init; }

    // Console-only, like ConsoleQuiet above: a supervisor that already
    // timestamps captured output - systemd/journald being the common
    // case, since journald stamps every line with its own arrival time
    // regardless of what the line itself contains - ends up showing two
    // timestamps per line otherwise, its own plus this process's. The
    // file sink's timestamp is never affected by this: a log file has no
    // such external stamping to duplicate, and is the only record of when
    // something happened once the process has exited.
    [property: TomlPropertyName("console_timestamps")]
    public bool ConsoleTimestamps { get; init; } = true;
}

// Blacklist always wins on match. An empty whitelist means blacklist-only
// mode (everyone not blacklisted is allowed); a non-empty whitelist
// switches to deny-by-default (only whitelisted numbers get through).
public sealed class CallerListConfig
{
    [property: TomlPropertyName("blacklist")]
    public List<string> Blacklist { get; init; } = [];

    [property: TomlPropertyName("whitelist")]
    public List<string> Whitelist { get; init; } = [];
}

public sealed class HoldConfig
{
    public const int MaxDelaySeconds = 120;

    // Resolved sounds are raw 8 kHz 16-bit PCM: 16000 bytes per second.
    public static TimeSpan SoundLength(string resolvedPcmPath) =>
        TimeSpan.FromSeconds(File.Exists(resolvedPcmPath) ? new FileInfo(resolvedPcmPath).Length / 16000.0 : 0);

    [property: TomlPropertyName("enabled")]
    public bool Enabled { get; init; } = false;

    [property: TomlPropertyName("sound")]
    public string? Sound { get; init; }

    // Unset: the hold lasts as long as `sound` plays once. Set: it lasts
    // exactly this long, looping `sound` (or silence without one).
    [property: TomlPropertyName("delay_seconds")]
    public int? DelaySeconds { get; init; }
}

// A PayPal payment ends the payer's hold early - see docs/payment.md.
public sealed class PayPalConfig
{
    [property: TomlPropertyName("enabled")]
    public bool Enabled { get; init; } = false;

    // An HttpListener prefix; PayPal reaches it through your HTTPS
    // reverse proxy.
    [property: TomlPropertyName("listen")]
    public string Listen { get; init; } = "http://127.0.0.1:8089/paypal/ipn/";

    [property: TomlPropertyName("receiver_email")]
    public string? ReceiverEmail { get; init; }

    [property: TomlPropertyName("currency")]
    public string Currency { get; init; } = "EUR";

    [property: TomlPropertyName("min_amount")]
    public double? MinAmount { get; init; }

    [property: TomlPropertyName("sandbox")]
    public bool Sandbox { get; init; } = false;
}

// Answering-machine fallback for when [nostr] is enabled but the callee
// never answers over Nostr within ring_timeout_seconds: the call is
// diverted to a local greeting + recording instead of ringing forever.
// Opt-in (disabled by default) - see docs/voicemail.md.
public sealed class VoicemailConfig
{
    [property: TomlPropertyName("enabled")]
    public bool Enabled { get; init; } = false;

    [property: TomlPropertyName("ring_timeout_seconds")]
    public int RingTimeoutSeconds { get; init; } = 20;

    [property: TomlPropertyName("max_recording_seconds")]
    public int MaxRecordingSeconds { get; init; } = 600;

    // Passed to Concentus.Oggfile.OpusOggWriteStream's resamplerQuality
    // parameter when encoding a recording - ConfigLoader rejects anything
    // outside Concentus' own 0-10 range.
    [property: TomlPropertyName("opus_resampler_quality")]
    public int OpusResamplerQuality { get; init; } = 5;

    // Optional. Same format rules as [sip].test_sound: raw 8 kHz 16-bit PCM
    // works directly, mono Opus (.opus) is decoded in-process. Falls back
    // to a short tone if unset.
    [property: TomlPropertyName("greeting_sound")]
    public string? GreetingSound { get; init; }

    // Relative to the config file's directory unless rooted.
    [property: TomlPropertyName("recordings_dir")]
    public string RecordingsDir { get; init; } = "voicemail";

    // Filename for a saved recording, relative to recordings_dir - joined
    // straight onto it, so must be a relative path with no ".." segment
    // (checked by ConfigLoader; a rooted value would otherwise silently
    // discard recordings_dir entirely via Path.Combine). Placeholders:
    // {timestamp} (yyyyMMdd-HHmmss), {caller} (the normalized caller
    // number), {call_id} (a per-call unique id, not a phone number). Must
    // include {timestamp} or {call_id} - also checked by ConfigLoader -
    // so recordings from different calls can't silently overwrite each
    // other.
    [property: TomlPropertyName("recording_filename")]
    public string RecordingFilename { get; init; } = "{timestamp}-{caller}.opus";

    // Optional. Relays to publish the voicemail NIP-17 DM to, if different
    // from [nostr].relays (e.g. target_npub advertises a separate NIP-17
    // kind:10050 DM inbox relay list). Falls back to Nostr.Sdk's default
    // NIP-17 relay resolution against [nostr].relays if unset/empty.
    [property: TomlPropertyName("dm_relays")]
    public List<string> DmRelays { get; init; } = [];

    // "file" (default) - no upload, no transcription: the recording is
    // just saved to recordings_dir and a plain-text notice is sent
    // instead, the zero-setup option. "audio" uploads an encrypted copy
    // of the recording to a Blossom server and sends a file message with
    // the link - requires blossom_servers below. "text" sends a
    // transcript instead - requires transcription_model_path below. If
    // "audio"/"text"'s own requirement isn't configured, Program.cs logs
    // a startup warning and falls back to "file"'s behavior instead of
    // failing to start - see docs/voicemail.md.
    [property: TomlPropertyName("delivery")]
    public string Delivery { get; init; } = "file";

    // Path to a GGML model file (e.g. downloaded via whisper.cpp's
    // models/download-ggml-model.sh), consumed by Whisper.net - the only
    // transcription engine supported (Voicemail/IVoicemailTranscriber.cs
    // is built to take more, but there's nothing to select between yet,
    // so there's no transcription_engine setting). Left unset isn't
    // itself an error: Program.cs logs a warning and falls back to
    // delivery = "file"'s behavior instead (see docs/voicemail.md).
    [property: TomlPropertyName("transcription_model_path")]
    public string? TranscriptionModelPath { get; init; }

    // Optional. An ISO 639-1 code (e.g. "en"); unset auto-detects the
    // spoken language per recording, at some accuracy/latency cost.
    [property: TomlPropertyName("transcription_language")]
    public string? TranscriptionLanguage { get; init; }

    // Consulted when delivery = "audio", and also when delivery = "text"
    // and transcription produces nothing (see
    // Voicemail/TranscribedTextDeliveryBackend.cs) - see docs/voicemail.md.
    // Blossom (BUD-01/BUD-02) server base URLs, tried in order until one
    // accepts the upload. Every entry present must be an absolute
    // http(s) URL, or "unix:<absolute path>" to reach a server listening
    // on a local Unix domain socket instead - ConfigLoader rejects a
    // malformed one at startup - but an empty list isn't itself an
    // error: Program.cs logs a warning and falls back to delivery =
    // "file"'s behavior instead (see docs/voicemail.md).
    [property: TomlPropertyName("blossom_servers")]
    public List<string> BlossomServers { get; init; } = [];
}
