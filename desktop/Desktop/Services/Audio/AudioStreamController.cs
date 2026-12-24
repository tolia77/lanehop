using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Services.Interfaces;
using SIPSorceryMedia.Abstractions;

namespace Desktop.Services.Audio;

/// <summary>
/// Owns the audio side of a WebRTC session: the remembered enable flag (D-07), the pump that
/// feeds PCM frames from the platform <see cref="IAudioCaptureService"/> into the per-peer
/// <see cref="AudioSource"/>, and the <c>webrtc.audio_status</c> relay to the browser.
/// Extracted from <see cref="WebRtcService"/> (Phase 48, D-11). Holds no reference to any video
/// type and never takes the video <c>_captureLock</c> (AREL-01).
/// Phase 48 adds: guarded capture calls, the 48 kHz mono contract check, a stall self-heal
/// (R48-03), rate-limited hot-path logging (R48-08) and per-second telemetry (R48-09).
/// </summary>
internal sealed class AudioStreamController : IDisposable
{
    private static readonly AudioCaptureStatus NotSupported =
        AudioCaptureStatus.Unavailable(AudioUnavailableReason.NotSupported);

    private readonly IAudioCaptureService? _capture;
    private readonly LogService _log;
    private readonly Func<string, Task> _sendSignal;
    private readonly Func<long> _nowMs;
    private readonly AudioHealTimings _timings;
    private readonly Action<Action> _schedule;
    private readonly RateLimitedLog _hotLog;
    private static readonly double TicksToUs = 1_000_000.0 / Stopwatch.Frequency;

    // Independent of WebRtcService's _offerLock and _captureLock (D-05/AREL-01): audio code
    // must never acquire a video lock, and video code must never acquire this one.
    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile bool _enabled;
    private bool _pumpAttached;
    private volatile AudioSource? _source;
    private volatile bool _disposed;

    // Guards the three fields below and starts each send, so messages leave in the order of the
    // statuses. May be taken while _lock is held, never the other way round.
    private readonly object _statusLock = new();
    private AudioCaptureStatus _lastStatus = AudioCaptureStatus.Off;
    private long _statusNumber;
    private bool _lastSendFailed;

    // Self-heal (R48-03). _lastFrameAtMs is written on the capture thread, read on the tick.
    private long _lastFrameAtMs;
    private int _healPending;
    private readonly Queue<long> _restarts = new(); // guarded by _lock
    private Timer? _monitor;                          // exists only while the pump is attached

    // Telemetry (R48-09): frame-path counters, drained once per second on the tick.
    private long _framesThisSecond;
    private long _encodeTicksThisSecond;
    private long _bytesThisSecond;
    private long _samplesSinceAttach;
    private long _attachedAtMs;
    private long _lastPumpEmitMs;
    private long _lastClockEmitMs;
    private long _pumpSeq;

    public AudioStreamController(
        IAudioCaptureService? capture,
        LogService log,
        Func<string, Task> sendSignal,
        Func<long>? nowMs = null,
        AudioHealTimings? timings = null,
        Action<Action>? schedule = null)
    {
        _capture = capture;
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _sendSignal = sendSignal ?? throw new ArgumentNullException(nameof(sendSignal));
        _nowMs = nowMs ?? (() => Environment.TickCount64);
        _timings = timings ?? AudioHealTimings.Default;
        _schedule = schedule ?? (a => Task.Run(a));
        _hotLog = new RateLimitedLog(log, _nowMs);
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
        var start = PumpStart.NotStarted;
        _lock.Wait();
        try
        {
            wasEnabled = _enabled;
            _enabled = enabled;
            if (enabled)
            {
                _restarts.Clear(); // an explicit audio.start gets a fresh self-heal budget
                start = StartPumpCore();
            }
            else StopPumpCore();
        }
        finally { _lock.Release(); }
        bool startedNow = start == PumpStart.Started;

        // Phase 45 R45-06: a fresh start reports itself via StatusChanged (forwarded by
        // OnCaptureStatusChanged), so only the cases it cannot report are sent here.
        // Phase 47: the browser clears its status on every enable click and waits for a fresh
        // one, so a repeated audio.start while the pump is already running must re-send the
        // current status. Sends happen outside _lock.
        if (enabled && _capture == null)
        {
            SendStatus(NotSupported);
        }
        else if (enabled && start is PumpStart.Rejected or PumpStart.Failed)
        {
            SendStatus(FailureStatus(start));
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
    /// Answers an <c>audio.start</c> that is not allowed. Starts nothing and remembers nothing; the
    /// browser asks again after a reconnect.
    /// </summary>
    public void RefuseStart() => SendStatus(NotSupported);

    /// <summary>
    /// D-07: audio resumes by itself after a reconnect if it was remembered enabled.
    /// Unconditional on purpose -- the enabled check lives inside the locked core (WR-01).
    /// </summary>
    public void OnPeerConnected()
    {
        PumpStart start;
        _lock.Wait();
        try { start = StartPumpCore(); }
        finally { _lock.Release(); }

        if (start is PumpStart.Rejected or PumpStart.Failed)
        {
            SendStatus(FailureStatus(start));
            return;
        }

        // A fresh start reports itself via StatusChanged. Otherwise (pump already attached,
        // or no capture service) re-send the current status so the browser is up to date
        // after the reconnect (R45-06).
        if (start != PumpStart.Started && _enabled)
        {
            SendStatus(_capture?.Status ?? NotSupported);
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
        // The capture has stopped, so its status is outdated. The next connect reports a new one.
        if (_enabled) ForgetFailedSend();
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
        ForgetFailedSend();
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
        lock (_statusLock)
        {
            _lastStatus = status;
            _lastSendFailed = false;
            _ = SendSignalSafe(JsonSerializer.Serialize(payload), ++_statusNumber);
        }
    }

    private async Task SendSignalSafe(string message, long number)
    {
        try { await _sendSignal(message); }
        catch (Exception ex)
        {
            _log.Error("AudioStreamController: failed to send audio status", ex);
            lock (_statusLock)
            {
                // A newer status has replaced this one, or the session has ended.
                if (number == _statusNumber) _lastSendFailed = true;
            }
        }
    }

    /// <summary>Sends the current status if the last message did not get out. Never throws.</summary>
    public void ResendFailedStatus()
    {
        lock (_statusLock)
        {
            // While audio is being switched, the switch itself reports the new status. A refused
            // start leaves audio off, so its status never matches the flag.
            if (_lastSendFailed &&
                (_lastStatus == NotSupported || _enabled == (_lastStatus.State != AudioCaptureState.Off)))
                SendStatus(_lastStatus);
        }
    }

    private void ForgetFailedSend()
    {
        lock (_statusLock)
        {
            _statusNumber++; // also for a send that has not failed yet
            _lastSendFailed = false;
        }
    }

    private enum PumpStart { NotStarted, Started, Rejected, Failed }

    private static AudioCaptureStatus FailureStatus(PumpStart start) => AudioCaptureStatus.Unavailable(
        start == PumpStart.Rejected ? AudioUnavailableReason.UnsupportedFormat : AudioUnavailableReason.Error);

    // Lockless core; must only be called while _lock is held.
    // Started only when this call attached the pump (and therefore called Start()).
    private PumpStart StartPumpCore()
    {
        if (_disposed) return PumpStart.NotStarted;
        if (!_enabled) return PumpStart.NotStarted; // WR-01: decided under _lock, never by a stale outside read
        if (_pumpAttached) return PumpStart.NotStarted; // idempotent

        if (_capture == null)
        {
            // No platform capture implementation registered. Must not throw -- the track
            // still exists on the peer connection, it simply sends no packets (L-05).
            _log.Info("AudioStreamController: no audio capture implementation registered, skipping audio pump");
            return PumpStart.NotStarted;
        }

        // R48-05: RTP durations are the mono 48 kHz sample count, so a capture that breaks the
        // contract would be mistimed -- refuse it instead.
        if (_capture.SampleRate != 48000 || _capture.Channels != 1)
        {
            _hotLog.Error("audio.contract",
                $"AudioStreamController: capture violates the 48 kHz mono contract ({_capture.SampleRate} Hz, {_capture.Channels} ch)",
                new InvalidOperationException("unsupported capture format"));
            return PumpStart.Rejected;
        }

        _capture.OnAudioFrame += OnCaptureFrame;
        try
        {
            _capture.Start();
        }
        catch (Exception ex)
        {
            // Start() must never throw (IAudioCaptureService contract); contain a capture that does.
            _capture.OnAudioFrame -= OnCaptureFrame;
            _hotLog.Error("audio.start", "AudioStreamController: audio capture start threw", ex);
            return PumpStart.Failed;
        }
        _pumpAttached = true;
        OnPumpAttachedCore();
        return PumpStart.Started;
    }

    // Lockless core; must only be called while _lock is held. Does NOT touch _enabled --
    // clearing the remembered flag is the caller's decision, which is exactly what makes
    // D-07's survive-reconnect behavior work.
    private void StopPumpCore()
    {
        if (!_pumpAttached) return;

        _capture!.OnAudioFrame -= OnCaptureFrame;
        _pumpAttached = false;
        _monitor?.Dispose();
        _monitor = null;
        try { _capture.Stop(); }
        catch (Exception ex) { _hotLog.Error("audio.stop", "AudioStreamController: audio capture stop threw", ex); }
    }

    private void OnPumpAttachedCore()
    {
        long now = _nowMs();
        Interlocked.Exchange(ref _lastFrameAtMs, now);
        _attachedAtMs = now;
        _lastPumpEmitMs = now;
        _lastClockEmitMs = now;
        Interlocked.Exchange(ref _samplesSinceAttach, 0);
        Interlocked.Exchange(ref _framesThisSecond, 0);
        Interlocked.Exchange(ref _encodeTicksThisSecond, 0);
        Interlocked.Exchange(ref _bytesThisSecond, 0);
        if (_timings.TickMs > 0)
        {
            _monitor = new Timer(_ => Tick(), null, _timings.TickMs, _timings.TickMs);
        }
    }

    // Runs on the capture implementation's own thread. An escaped exception here would kill
    // the process, so the entire body is wrapped in try/catch (T-44-05). No per-frame logging:
    // failures go through the rate limiter, metrics through Interlocked counters.
    private void OnCaptureFrame(byte[] buffer, int length)
    {
        try
        {
            Interlocked.Exchange(ref _lastFrameAtMs, _nowMs());
            int sampleCount = length / 2;
            var samples = new short[sampleCount];
            // The contract says the source buffer may be reused by the caller after this
            // handler returns, so never hand it onward -- copy out.
            Buffer.BlockCopy(buffer, 0, samples, 0, sampleCount * 2);

            var source = _source;
            if (source != null)
            {
                long t0 = Stopwatch.GetTimestamp();
                // Duration 0: AudioSource derives RTP units from the sample count (R48-05).
                source.ExternalAudioSourceRawSample(AudioSamplingRatesEnum.Rate48kHz, 0, samples);
                Interlocked.Add(ref _encodeTicksThisSecond, Stopwatch.GetTimestamp() - t0);
                Interlocked.Add(ref _bytesThisSecond, source.LastEncodedBytes);
            }
            Interlocked.Increment(ref _framesThisSecond);
            Interlocked.Add(ref _samplesSinceAttach, sampleCount);
        }
        catch (Exception ex)
        {
            _hotLog.Error("audio.frame", "AudioStreamController: audio capture frame handling failed", ex);
        }
    }

    // ---- Monitor tick: self-heal + telemetry ------------------------------------------------

    /// <summary>Test seam: runs one monitor tick synchronously (production uses the timer).</summary>
    internal void TickForTest() => Tick();

    private void Tick()
    {
        try
        {
            if (!_pumpAttached || _capture == null) return;
            long now = _nowMs();
            EmitTelemetry(now);

            // The capture's own recovery (Linux re-probe, Windows device change) owns any
            // window in which it does not report Capturing.
            if (_capture.Status.State != AudioCaptureState.Capturing) return;
            if (now - Interlocked.Read(ref _lastFrameAtMs) < _timings.StallMs) return;
            if (Interlocked.Exchange(ref _healPending, 1) == 1) return;
            // Never restart inline (timer or capture thread): queue it to a worker.
            _schedule(Heal);
        }
        catch (Exception ex)
        {
            _hotLog.Error("audio.tick", "AudioStreamController: monitor tick failed", ex);
        }
    }

    private void Heal()
    {
        bool exhausted = false;
        try
        {
            _lock.Wait();
            try
            {
                long now = _nowMs();
                if (!_pumpAttached || !_enabled || _capture == null) return;
                if (_capture.Status.State != AudioCaptureState.Capturing) return;
                long gap = now - Interlocked.Read(ref _lastFrameAtMs);
                if (gap < _timings.StallMs) return; // frames came back while queued

                while (_restarts.Count > 0 && now - _restarts.Peek() >= _timings.BudgetWindowMs) _restarts.Dequeue();
                if (_restarts.Count >= _timings.MaxRestarts)
                {
                    exhausted = true;
                    StopPumpCore();
                    EnqueueSelfHeal(_restarts.Count + 1, gap, "exhausted");
                    _log.Warning($"AudioStreamController: self-heal budget exhausted ({_timings.MaxRestarts} restarts in {_timings.BudgetWindowMs / 1000} s), audio stays enabled until the next start");
                }
                else
                {
                    _restarts.Enqueue(now);
                    _log.Info($"AudioStreamController: no audio frames for {gap} ms, restarting capture (attempt {_restarts.Count})");
                    try { _capture.Stop(); }
                    catch (Exception ex) { _hotLog.Error("audio.stop", "AudioStreamController: audio capture stop threw", ex); }
                    try { _capture.Start(); }
                    catch (Exception ex) { _hotLog.Error("audio.start", "AudioStreamController: audio capture start threw", ex); }
                    Interlocked.Exchange(ref _lastFrameAtMs, _nowMs());
                    EnqueueSelfHeal(_restarts.Count, gap, "restarted");
                }
            }
            finally { _lock.Release(); }
        }
        catch (Exception ex)
        {
            _hotLog.Error("audio.heal", "AudioStreamController: self-heal failed", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _healPending, 0);
        }

        if (exhausted) SendStatus(AudioCaptureStatus.Unavailable(AudioUnavailableReason.Error));
    }

    private void EnqueueSelfHeal(int attempt, long gapMs, string outcome) =>
        _log.EnqueueTiming(new TimingEntry
        {
            Area = "audio",
            Event = "self_heal",
            ParamsText = $"attempt={attempt} gap_ms={gapMs} outcome={outcome}",
        });

    private void EmitTelemetry(long now)
    {
        if (now - _lastPumpEmitMs >= 1000)
        {
            _lastPumpEmitMs = now;
            long frames = Interlocked.Exchange(ref _framesThisSecond, 0);
            long encodeTicks = Interlocked.Exchange(ref _encodeTicksThisSecond, 0);
            long bytes = Interlocked.Exchange(ref _bytesThisSecond, 0);
            _log.EnqueueTiming(new TimingEntry
            {
                Seq = ++_pumpSeq,
                Area = "audio",
                Event = "pump",
                DurationUs = frames > 0 ? (int)(encodeTicks * TicksToUs / frames) : 0,
                SentBytes = (int)Math.Min(bytes, int.MaxValue),
                ParamsText = $"frames={frames}",
            });
        }

        if (now - _lastClockEmitMs >= 60_000)
        {
            _lastClockEmitMs = now;
            long samples = Interlocked.Read(ref _samplesSinceAttach);
            long wallMs = now - _attachedAtMs;
            long ppm = wallMs > 0 ? (long)Math.Round((samples / 48.0 - wallMs) / wallMs * 1_000_000) : 0;
            _log.EnqueueTiming(new TimingEntry
            {
                Area = "audio",
                Event = "clock",
                ParamsText = $"samples={samples} wall_ms={wallMs} ppm={ppm}",
            });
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
        ForgetFailedSend();
        if (_capture != null)
        {
            _capture.StatusChanged -= OnCaptureStatusChanged;
        }
    }
}
