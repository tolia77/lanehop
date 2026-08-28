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

        var encoded = _encoder.EncodeAudio(sample, format);
        if (encoded != null && encoded.Length > 0)
        {
            uint durationRtpUnits = durationMilliseconds > 0
                ? AudioClockRate * durationMilliseconds / 1000
                : (uint)sample.Length;
            OnAudioSourceEncodedSample.Invoke(durationRtpUnits, encoded);
        }
    }

    public void Dispose()
    {
        _closed = true;
        _encoder.Dispose();
    }
}
