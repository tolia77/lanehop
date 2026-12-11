using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SIPSorcery.Media;
using SIPSorceryMedia.Abstractions;

namespace ReControl.Desktop.Services;

/// <summary>
/// IAudioSource implementation that encodes raw PCM using SIPSorcery's managed
/// <see cref="AudioEncoder"/> (Concentus-backed Opus), restricted to Opus only. Structural
/// mirror of <see cref="FFmpegVideoSource"/> for the audio side of the peer connection.
/// No FFmpeg dependency — the Opus codec is fully managed and ships inside the already-pinned
/// SIPSorcery 10.0.3 package.
/// </summary>
internal sealed class AudioSource : IAudioSource, IDisposable
{
    private const uint AudioClockRate = 48000; // Opus RTP clock rate; source is 48 kHz mono.

    private readonly AudioEncoder _encoder;
    private readonly MediaFormatManager<AudioFormat> _formatManager;
    private bool _closed;
    private bool _paused;

    public event EncodedSampleDelegate? OnAudioSourceEncodedSample;
    public event Action<EncodedAudioFrame>? OnAudioSourceEncodedFrameReady;
    public event RawAudioSampleDelegate? OnAudioSourceRawSample;
    public event SourceErrorDelegate? OnAudioSourceError;

    /// <summary>Size of the last encoded packet in bytes (telemetry only).</summary>
    public int LastEncodedBytes { get; private set; }

    public AudioSource()
    {
        _encoder = new AudioEncoder(new[] { AudioCommonlyUsedFormats.OpusWebRTC });
        _formatManager = new MediaFormatManager<AudioFormat>(_encoder.SupportedFormats);
    }

    public List<AudioFormat> GetAudioSourceFormats() => _formatManager.GetSourceFormats();
    public void SetAudioSourceFormat(AudioFormat audioFormat) => _formatManager.SetSelectedFormat(audioFormat);
    public void RestrictFormats(Func<AudioFormat, bool> filter) => _formatManager.RestrictFormats(filter);
    public bool HasEncodedAudioSubscribers() => OnAudioSourceEncodedSample != null;
    public bool IsAudioSourcePaused() => _paused;

    public Task PauseAudio() { _paused = true; return Task.CompletedTask; }
    public Task ResumeAudio() { _paused = false; return Task.CompletedTask; }
    public Task StartAudio() { _closed = false; return Task.CompletedTask; }
    public Task CloseAudio() { _closed = true; return Task.CompletedTask; }

    public void ExternalAudioSourceRawSample(AudioSamplingRatesEnum samplingRate, uint durationMilliseconds, short[] sample)
    {
        if (_closed) return;
        if (_paused) return;
        if (OnAudioSourceEncodedSample == null) return;

        var format = _formatManager.SelectedFormat;
        if (format.IsEmpty()) return;

        // The capture contract is mono, but WebRTC Opus is always declared stereo
        // (opus/48000/2) and the encoder reads its input as interleaved L/R. Passing mono
        // through packed 20 ms into 10 ms at double pitch while the RTP timestamp still
        // advanced 20 ms, so the browser concealed the missing half — heard as crackling.
        var pcm = format.ChannelCount > 1 ? Upmix(sample, format.ChannelCount) : sample;
        var encoded = _encoder.EncodeAudio(pcm, format);
        if (encoded != null && encoded.Length > 0)
        {
            LastEncodedBytes = encoded.Length;
            // RTP units are per channel: the mono sample count is the frame length. Callers
            // pass durationMilliseconds = 0 (the normal path, Phase 48 R48-05) so the duration
            // is the exact sample count; the millisecond form truncates for odd frame sizes.
            uint durationRtpUnits = durationMilliseconds > 0
                ? AudioClockRate * durationMilliseconds / 1000
                : (uint)sample.Length;
            OnAudioSourceEncodedSample.Invoke(durationRtpUnits, encoded);
        }
    }

    /// <summary>Duplicates each mono sample into <paramref name="channels"/> interleaved channels.</summary>
    private static short[] Upmix(short[] mono, int channels)
    {
        var interleaved = new short[mono.Length * channels];
        for (int i = 0, o = 0; i < mono.Length; i++)
        {
            for (int c = 0; c < channels; c++) interleaved[o++] = mono[i];
        }
        return interleaved;
    }

    public void Dispose()
    {
        _closed = true;
        _encoder.Dispose();
    }
}
