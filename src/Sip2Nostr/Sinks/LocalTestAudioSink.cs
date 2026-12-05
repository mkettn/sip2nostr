using Serilog;
using SIPSorcery.Media;
using SIPSorceryMedia.Abstractions;
using Sip2Nostr.Hub;
using Sip2Nostr.Shared;

namespace Sip2Nostr.Sinks;

// Local-only fallback for [nostr].enabled = false (dev/testing without a
// Nostr relay): answers straight away - there's no ring/answer decision
// to make here - then plays [sip].test_sound (or a sine wave if none is
// configured) on loop until the caller hangs up, via SIPSorcery's own
// AudioExtrasSource wired into Call.Audio.SendEncodedSample. Never
// records or forwards anywhere.
public sealed class LocalTestAudioSink(
    string? testSound,
    string configDirectory,
    ILogger logger) : ICallSink
{
    public async Task<bool> TryHandleAsync(Call call, CancellationToken ct)
    {
        if (!await call.AnswerAsync())
        {
            logger.Information("Call {CallId} was gone before test audio could start.", call.CallId);
            return true;
        }

        var testAudioSource = new AudioExtrasSource(new AudioEncoder(), new AudioSourceOptions { AudioSource = AudioSourcesEnum.Silence });
        testAudioSource.SetAudioSourceFormat(call.AudioFormat);
        testAudioSource.OnAudioSourceEncodedSample += call.Audio.SendEncodedSample;
        ConfigureTestAudioSource(testAudioSource);

        try
        {
            await testAudioSource.StartAudio();
            await call.WhenRemoteHungUp;
        }
        finally
        {
            await testAudioSource.CloseAudio();
        }

        return true;
    }

    private void ConfigureTestAudioSource(AudioExtrasSource testAudioSource)
    {
        if (!string.IsNullOrWhiteSpace(testSound))
        {
            var soundPath = SoundFileResolver.Resolve(testSound, configDirectory, logger);
            if (soundPath is not null)
            {
                logger.Information("Playing local test sound {SoundPath} on loop.", soundPath);
                testAudioSource.SetSource(new AudioSourceOptions
                {
                    AudioSource = AudioSourcesEnum.Music,
                    MusicFile = soundPath,
                    MusicInputSamplingRate = AudioSamplingRatesEnum.Rate8KHz,
                });
                return;
            }

            logger.Warning(
                "Configured sound file {SoundPath} could not be used; sending sine wave instead.",
                testSound);
        }
        else
        {
            logger.Information("No test sound configured; sending sine wave test audio.");
        }

        testAudioSource.SetSource(AudioSourcesEnum.SineWave);
    }
}
