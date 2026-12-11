using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ReControl.Desktop.Services.Interfaces;
using SIPSorceryMedia.Abstractions;

namespace ReControl.Desktop.Services.Audio;

/// <summary>
/// Owns the audio side of a WebRTC session: the remembered enable flag (D-07), the pump that
/// feeds PCM frames from the platform <see cref="IAudioCaptureService"/> into the per-peer
/// <see cref="AudioSource"/>, and the <c>webrtc.audio_status</c> relay to the browser.
/// Extracted from <see cref="WebRtcService"/> (Phase 48, D-11). Holds no reference to any video
/// type and never takes the video <c>_captureLock</c> (AREL-01).
/// </summary>
internal sealed class AudioStreamController : IDisposable
{
    private readonly IAudioCaptureService? _capture;
    private readonly LogService _log;
    private readonly Func<string, Task> _sendSignal;
    private readonly Func<long> _nowMs;

    // Independent of WebRtcService's _offerLock and _captureLock (D-05/AREL-01): audio code
    // must never acquire a video lock, and video code must never acquire this one.
    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile bool _enabled;
    private bool _pumpAttached;
    private volatile AudioSource? _source;
    private volatile bool _disposed;

    public AudioStreamController(
        IAudioCaptureService? capture,
        LogService log,
        Func<string, Task> sendSignal,
        Func<long>? nowMs = null)
    {
        _capture = capture;
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _sendSignal = sendSignal ?? throw new ArgumentNullException(nameof(sendSignal));
        _nowMs = nowMs ?? (() => Environment.TickCount64);
        if (_capture != null)
        {
            _capture.StatusChanged += OnCaptureStatusChanged;
            _log.Info($"AudioStreamController: audio capture available (SampleRate={_capture.SampleRate}, Channels={_capture.Channels})");
        }
    }

    /// <summary>
    /// Whether audio is enabled (remembered across reconnects per D-07; cleared by
    /// <see cref="Reset"/> and <see cref="Dispose"/>).
    /// </summary>
    public bool Enabled => _enabled;

    /// <summary>Hands in the per-peer-connection Opus encoder that captured frames feed.</summary>
    public void AttachSource(AudioSource source) => _source = source;

    /// <summary>Drops the per-peer-connection encoder; no frame reaches it after this returns.</summary>
    public void DetachSource() => _source = null;

    /// <summary>
    /// <c>audio.start</c> / <c>audio.stop</c>. The Opus track itself is always present on the
    /// peer connection (L-01/ASTR-02); this only starts/stops the flow of PCM frames into it.
    /// </summary>
    public void SetEnabled(bool enabled)
    {
        _log.Info($"AudioStreamController: audio enabled -> {enabled}");
        // WR-01: the flag is written under _lock so it is ordered with the enabled check
        // inside StartPumpCore. A connected transition racing an audio.stop can then never
        // re-attach the pump after the stop completed.
        bool wasEnabled;
        bool startedNow = false;
        _lock.Wait();
        try
        {
            wasEnabled = _enabled;
            _enabled = enabled;
            if (enabled) startedNow = StartPumpCore();
            else StopPumpCore();
        }
        finally { _lock.Release(); }

        // Phase 45 R45-06: a fresh start reports itself via StatusChanged (forwarded by
        // OnCaptureStatusChanged), so only the cases it cannot report are sent here.
        // Phase 47: the browser clears its status on every enable click and waits for a fresh
        // one, so a repeated audio.start while the pump is already running must re-send the
        // current status. Sends happen outside _lock.
        if (enabled && _capture == null)
        {
            SendStatus(AudioCaptureStatus.Unavailable(AudioUnavailableReason.NotSupported));
        }
        else if (enabled && !startedNow && _capture!.Status.State != AudioCaptureState.Off)
        {
            SendStatus(_capture.Status);
        }
        else if (!enabled && wasEnabled)
        {
            SendStatus(AudioCaptureStatus.Off);
        }
    }

    /// <summary>
    /// D-07: audio resumes by itself after a reconnect if it was remembered enabled.
    /// Unconditional on purpose -- the enabled check lives inside the locked core (WR-01).
    /// </summary>
    public void OnPeerConnected()
    {
        bool startedNow;
        _lock.Wait();
        try { startedNow = StartPumpCore(); }
        finally { _lock.Release(); }

        // A fresh start reports itself via StatusChanged. Otherwise (pump already attached,
        // or no capture service) re-send the current status so the browser is up to date
        // after the reconnect (R45-06).
        if (!startedNow && _enabled)
        {
            SendStatus(_capture?.Status
                ?? AudioCaptureStatus.Unavailable(AudioUnavailableReason.NotSupported));
        }
    }

    /// <summary>
    /// Detaches the pump on a disconnect/teardown. The enable flag is deliberately preserved
    /// (D-07) -- only <see cref="Reset"/> and <see cref="Dispose"/> clear it.
    /// </summary>
    public void OnPeerDisconnected()
    {
        _lock.Wait();
        try { StopPumpCore(); }
        finally { _lock.Release(); }
    }

    /// <summary>
    /// Hard stop for <c>webrtc.stop</c>. D-07 landmine: webrtc.stop means the operator left the
    /// session, so the remembered enable flag must NOT survive it -- otherwise audio silently
    /// resumes on the next offer and AUI-06 breaks.
    /// </summary>
    public void Reset()
    {
        bool wasEnabled;
        _lock.Wait();
        try
        {
            wasEnabled = _enabled;
            _enabled = false;
            StopPumpCore();
        }
        finally { _lock.Release(); }
        if (wasEnabled) SendStatus(AudioCaptureStatus.Off);
    }

    // Forwards capture status changes while audio is enabled. Capture-side Off is not
    // forwarded: it happens when the pump detaches on a disconnect while audio stays
    // enabled (D-07); the explicit "off" is sent by SetEnabled(false)/Reset() instead.
    private void OnCaptureStatusChanged(AudioCaptureStatus status)
    {
        if (!_enabled || status.State == AudioCaptureState.Off) return;
        SendStatus(status);
    }

    private void SendStatus(AudioCaptureStatus status)
    {
        _log.Info($"AudioStreamController: audio status -> {status.WireState}{(status.WireReason is { } r ? $" ({r})" : "")}");
        var payload = status.WireReason is { } reason
            ? (object)new { command = "webrtc.audio_status", payload = new { state = status.WireState, reason } }
            : new { command = "webrtc.audio_status", payload = new { state = status.WireState } };
        _ = SendSignalSafe(JsonSerializer.Serialize(payload));
    }

    private async Task SendSignalSafe(string message)
    {
        try { await _sendSignal(message); }
        catch (Exception ex) { _log.Error("AudioStreamController: failed to send audio status", ex); }
    }

    // Lockless core; must only be called while _lock is held.
    // Returns true only when this call attached the pump (and therefore called Start()).
    private bool StartPumpCore()
    {
        if (_disposed) return false;
        if (!_enabled) return false; // WR-01: decided under _lock, never by a stale outside read
        if (_pumpAttached) return false; // idempotent

        if (_capture == null)
        {
            // No platform capture implementation registered. Must not throw -- the track
            // still exists on the peer connection, it simply sends no packets (L-05).
            _log.Info("AudioStreamController: no audio capture implementation registered, skipping audio pump");
            return false;
        }

        _capture.OnAudioFrame += OnCaptureFrame;
        _capture.Start();
        _pumpAttached = true;
        return true;
    }

    // Lockless core; must only be called while _lock is held. Does NOT touch _enabled --
    // clearing the remembered flag is the caller's decision, which is exactly what makes
    // D-07's survive-reconnect behavior work.
    private void StopPumpCore()
    {
        if (!_pumpAttached) return;

        _capture!.OnAudioFrame -= OnCaptureFrame;
        _capture.Stop();
        _pumpAttached = false;
    }

    // Runs on the capture implementation's own thread. An escaped exception here would kill
    // the process, so the entire body is wrapped in try/catch (T-44-05). No per-frame logging.
    private void OnCaptureFrame(byte[] buffer, int length)
    {
        try
        {
            int sampleCount = length / 2;
            var samples = new short[sampleCount];
            // The contract says the source buffer may be reused by the caller after this
            // handler returns, so never hand it onward -- copy out.
            Buffer.BlockCopy(buffer, 0, samples, 0, sampleCount * 2);

            uint durationMs = (uint)(samples.Length * 1000 / _capture!.SampleRate);
            _source?.ExternalAudioSourceRawSample(AudioSamplingRatesEnum.Rate48kHz, durationMs, samples);
        }
        catch (Exception ex)
        {
            _log.Error("AudioStreamController: audio capture frame handling failed", ex);
        }
    }

    /// <summary>
    /// Hard exit like <see cref="Reset"/> but sends nothing. Does NOT dispose the capture
    /// service: it is a DI singleton with process lifetime.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _enabled = false;
        OnPeerDisconnected();
        if (_capture != null)
        {
            _capture.StatusChanged -= OnCaptureStatusChanged;
        }
    }
}
