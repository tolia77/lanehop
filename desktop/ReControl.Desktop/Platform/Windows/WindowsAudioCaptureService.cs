using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using ReControl.Desktop.Services;
using ReControl.Desktop.Services.Audio;
using ReControl.Desktop.Services.Interfaces;

namespace ReControl.Desktop.Platform.Windows;

/// <summary>
/// Windows system-output (loopback) capture of the default render device via NAudio WASAPI
/// (Phase 45: ACAP-01, ACAP-03, ACAP-05). Output always honours the
/// <see cref="IAudioCaptureService"/> contract — 48 kHz mono s16le in 20 ms frames — whatever the
/// device mix format, via <see cref="PcmFrameAssembler"/>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Silence: WASAPI loopback stops calling back while nothing plays, so a
/// <see cref="SilenceGapWatchdog"/> fills genuine gaps with zero frames (R45-03).</item>
/// <item>Availability: <see cref="Start"/> never throws and is bounded to
/// <see cref="StartTimeoutMs"/>; failures become <c>Unavailable(reason)</c> (R45-04).</item>
/// <item>Device changes: follows the default render device and recovers from a lost device
/// on the next default-device change (R45-05).</item>
/// <item>Freeze: <see cref="LoopbackStallDetector"/> restarts a capture that delivers nothing while
/// the device's own meter shows sound; the silence filler hides this from the controller.</item>
/// <item>Locks: <c>_lifecycle</c> serializes Start/Stop/restart; <c>_emitLock</c> serializes
/// frame emission (assembler pushes and silence) so no frame is emitted after a session is
/// torn down; <c>_raiseLock</c> orders StatusChanged events. StatusChanged is never raised
/// while holding <c>_lifecycle</c>.</item>
/// </list>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class WindowsAudioCaptureService : IAudioCaptureService
{
    internal const int StartTimeoutMs = 3000;
    private const int WatchdogTickMs = 10;
    private const int DeviceChangeDebounceMs = 500;
    private const int HResultElementNotFound = unchecked((int)0x80070490);

    private readonly LogService _log;
    // Hot-path failures (per-chunk / per-tick) are rate-limited so a persistent fault cannot
    // become per-frame logging (Phase 48, R48-08).
    private readonly RateLimitedLog _hotLog;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _emitLock = new();
    private readonly object _raiseLock = new();
    private readonly object _statusLock = new();
    private readonly SilenceGapWatchdog _watchdog = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly LoopbackStallDetector _stall = new();
    private readonly byte[] _silenceFrame = new byte[PcmFrameAssembler.BytesPerFrame];

    private bool _started;
    private bool _disposed;
    private Session? _session;
    private Timer? _watchdogTimer;
    private Timer? _stallTimer;
    private int _stallCheckRunning;
    private Timer? _restartTimer;
    private MMDeviceEnumerator? _enumerator;
    private MMDeviceNotificationClient? _notifications;

    private AudioCaptureStatus _status = AudioCaptureStatus.Off;
    private long _statusSeq;

    public WindowsAudioCaptureService(LogService log)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _hotLog = new RateLimitedLog(log);
    }

    public int SampleRate => PcmFrameAssembler.OutputSampleRate;

    public int Channels => 1;

    public event Action<byte[], int>? OnAudioFrame;

    public event Action<AudioCaptureStatus>? StatusChanged;

    public AudioCaptureStatus Status
    {
        get { lock (_statusLock) return _status; }
    }

    public void Start()
    {
        long seq = 0;
        _lifecycle.Wait();
        try
        {
            if (_started || _disposed) return;
            _started = true;
            seq = SetStatus(OpenSessionLocked());
        }
        catch (Exception ex)
        {
            _log.Error("WindowsAudioCaptureService: start failed", ex);
            seq = SetStatus(AudioCaptureStatus.Unavailable(AudioUnavailableReason.Error));
        }
        finally
        {
            _lifecycle.Release();
        }

        RaiseStatus(seq);
    }

    public void Stop()
    {
        long seq = 0;
        _lifecycle.Wait();
        try
        {
            if (!_started) return;
            _started = false;
            _restartTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            CloseSessionLocked();
            DisposeNotificationsLocked();
            seq = SetStatus(AudioCaptureStatus.Off);
        }
        catch (Exception ex)
        {
            _log.Error("WindowsAudioCaptureService: stop failed", ex);
        }
        finally
        {
            _lifecycle.Release();
        }

        RaiseStatus(seq);
    }

    public void Dispose()
    {
        Stop();
        _disposed = true;
        _restartTimer?.Dispose();
        _restartTimer = null;
    }

    // ---- Session lifecycle (callers hold _lifecycle) ---------------------------------------

    private AudioCaptureStatus OpenSessionLocked()
    {
        // WASAPI initialization runs on a worker so a wedged audio stack cannot block the caller
        // (the command dispatcher) beyond StartTimeoutMs (R45-04).
        var init = Task.Run(CreateSession);
        if (!init.Wait(StartTimeoutMs))
        {
            _log.Warning($"WindowsAudioCaptureService: initialization exceeded {StartTimeoutMs} ms");
            // Whatever the late init produces must not leak or start emitting.
            init.ContinueWith(t => t.Result.Session?.Dispose(), TaskScheduler.Default);
            return AudioCaptureStatus.Unavailable(AudioUnavailableReason.StartTimeout);
        }

        var (session, status) = init.Result;
        if (session == null) return status;

        _session = session;
        lock (_emitLock)
        {
            _watchdog.Reset(_clock.ElapsedMilliseconds);
            session.Active = true;
        }
        _watchdogTimer ??= new Timer(OnWatchdogTick, null, WatchdogTickMs, WatchdogTickMs);
        _stallTimer ??= new Timer(OnStallTick, null, LoopbackStallDetector.CheckIntervalMs, LoopbackStallDetector.CheckIntervalMs);
        _log.Info($"WindowsAudioCaptureService: capturing '{session.DeviceName}' ({session.FormatDescription})");
        return status;
    }

    private void CloseSessionLocked(bool wedged = false)
    {
        var session = _session;
        _session = null;

        _watchdogTimer?.Dispose();
        _watchdogTimer = null;
        _stallTimer?.Dispose();
        _stallTimer = null;

        if (session == null) return;
        // Deactivate under _emitLock: waits for any in-flight emission, and guarantees no frame
        // from this session is emitted afterwards.
        lock (_emitLock) session.Active = false;
        // Disposing joins the capture thread, which may never return if the capture is wedged.
        if (wedged) Task.Run(session.Dispose);
        else session.Dispose();
    }

    private (Session? Session, AudioCaptureStatus Status) CreateSession()
    {
        MMDevice? device = null;
        WasapiLoopbackCapture? capture = null;
        try
        {
            EnsureNotifications();

            if (!_enumerator!.TryGetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia, out device))
            {
                _log.Info("WindowsAudioCaptureService: no default render device");
                return (null, AudioCaptureStatus.Unavailable(AudioUnavailableReason.NoDevice));
            }

            capture = new WasapiLoopbackCapture(device);
            var format = capture.WaveFormat;
            var encoding = WaveFormatMapping.ToSampleEncoding(format);
            if (encoding == null)
            {
                _log.Warning($"WindowsAudioCaptureService: unsupported mix format {format}");
                capture.Dispose();
                device.Dispose();
                return (null, AudioCaptureStatus.Unavailable(AudioUnavailableReason.UnsupportedFormat));
            }

            var session = new Session(device, capture, new PcmFrameAssembler(format.SampleRate, format.Channels, encoding.Value), format.ToString());
            capture.DataAvailable += (_, e) => OnDataAvailable(session, e);
            capture.RecordingStopped += (_, e) => OnRecordingStopped(session, e);
            capture.StartRecording();
            return (session, AudioCaptureStatus.Capturing);
        }
        catch (COMException ex) when (ex.HResult == HResultElementNotFound)
        {
            capture?.Dispose();
            device?.Dispose();
            _log.Info("WindowsAudioCaptureService: render endpoint not found");
            return (null, AudioCaptureStatus.Unavailable(AudioUnavailableReason.NoDevice));
        }
        catch (COMException ex)
        {
            capture?.Dispose();
            device?.Dispose();
            _log.Error("WindowsAudioCaptureService: audio service unavailable", ex);
            return (null, AudioCaptureStatus.Unavailable(AudioUnavailableReason.AudioServiceUnavailable));
        }
        catch (Exception ex)
        {
            capture?.Dispose();
            device?.Dispose();
            _log.Error("WindowsAudioCaptureService: capture initialization failed", ex);
            return (null, AudioCaptureStatus.Unavailable(AudioUnavailableReason.Error));
        }
    }

    // ---- Device changes (R45-05) ------------------------------------------------------------

    private void EnsureNotifications()
    {
        // Runs on the init worker; _lifecycle (held by the caller thread) serializes it.
        if (_enumerator != null) return;
        _enumerator = new MMDeviceEnumerator();
        _notifications = _enumerator.CreateNotificationClient(false);
        _notifications.DefaultDeviceChanged += OnDefaultDeviceChanged;
    }

    private void DisposeNotificationsLocked()
    {
        try
        {
            if (_notifications != null)
            {
                _notifications.DefaultDeviceChanged -= OnDefaultDeviceChanged;
                _notifications.Dispose();
            }
            _enumerator?.Dispose();
        }
        catch (Exception ex)
        {
            _log.Error("WindowsAudioCaptureService: releasing device notifications failed", ex);
        }
        finally
        {
            _notifications = null;
            _enumerator = null;
        }
    }

    private void OnDefaultDeviceChanged(object? sender, DefaultDeviceChangedEventArgs e)
    {
        try
        {
            if (e.Flow != DataFlow.Render || e.Role != Role.Multimedia) return;
            // Debounce: Windows raises bursts of notifications for one switch.
            _restartTimer ??= new Timer(_ => RestartOnNewDefault(), null, Timeout.Infinite, Timeout.Infinite);
            _restartTimer.Change(DeviceChangeDebounceMs, Timeout.Infinite);
        }
        catch (Exception ex)
        {
            _log.Error("WindowsAudioCaptureService: default-device notification failed", ex);
        }
    }

    private void RestartOnNewDefault() =>
        Restart("default render device changed, restarting capture", wedged: false);

    private void Restart(string why, bool wedged, Session? onlyIf = null)
    {
        long seq = 0;
        try
        {
            _lifecycle.Wait();
            try
            {
                if (!_started || _disposed) return;
                if (onlyIf != null && !ReferenceEquals(_session, onlyIf)) return;
                if (wedged) _log.Warning($"WindowsAudioCaptureService: {why}");
                else _log.Info($"WindowsAudioCaptureService: {why}");
                CloseSessionLocked(wedged);
                seq = SetStatus(OpenSessionLocked());
            }
            finally
            {
                _lifecycle.Release();
            }
        }
        catch (Exception ex)
        {
            _log.Error("WindowsAudioCaptureService: restarting capture failed", ex);
        }

        RaiseStatus(seq);
    }

    private void OnRecordingStopped(Session session, StoppedEventArgs e)
    {
        // A null exception is our own StopRecording(); only an error means the device was lost.
        if (e.Exception == null || !session.Active) return;
        _log.Error("WindowsAudioCaptureService: capture stopped unexpectedly", e.Exception);

        // Leave the callback thread before touching the lifecycle.
        Task.Run(() =>
        {
            long seq = 0;
            try
            {
                _lifecycle.Wait();
                try
                {
                    if (!_started || !ReferenceEquals(_session, session)) return;
                    CloseSessionLocked();
                    // Recovery happens on the next default-device change.
                    seq = SetStatus(AudioCaptureStatus.Unavailable(AudioUnavailableReason.DeviceLost));
                }
                finally
                {
                    _lifecycle.Release();
                }
            }
            catch (Exception ex)
            {
                _log.Error("WindowsAudioCaptureService: handling a lost device failed", ex);
            }

            RaiseStatus(seq);
        });
    }

    // ---- Frame emission (_emitLock) ---------------------------------------------------------

    private void OnDataAvailable(Session session, WaveInEventArgs e)
    {
        try
        {
            lock (_emitLock)
            {
                if (!session.Active || e.BytesRecorded <= 0) return;
                _watchdog.NoteData(_clock.ElapsedMilliseconds);
                _stall.NoteData();
                session.Assembler.Push(e.Buffer.AsSpan(0, e.BytesRecorded), EmitFrame);
            }
        }
        catch (Exception ex)
        {
            // Never let an exception escape onto the WASAPI capture thread.
            _hotLog.Error("wasapi.data", "WindowsAudioCaptureService: processing captured audio failed", ex);
        }
    }

    private void OnWatchdogTick(object? state)
    {
        try
        {
            lock (_emitLock)
            {
                if (_session is not { Active: true }) return;
                int due = _watchdog.SilenceFramesDue(_clock.ElapsedMilliseconds);
                for (int i = 0; i < due; i++) EmitFrame(_silenceFrame);
            }
        }
        catch (Exception ex)
        {
            _hotLog.Error("wasapi.watchdog", "WindowsAudioCaptureService: silence watchdog failed", ex);
        }
    }

    private void OnStallTick(object? state)
    {
        if (Interlocked.Exchange(ref _stallCheckRunning, 1) == 1) return;
        try
        {
            var session = _session;
            if (session is not { Active: true }) return;
            if (!_stall.Check(_clock.ElapsedMilliseconds, session.Device.AudioMeterInformation.MasterPeakValue)) return;
            Task.Run(() => Restart("sound is playing but capture delivers nothing, restarting capture", wedged: true, onlyIf: session));
        }
        catch (Exception ex)
        {
            // Also reached when the device is released during the check.
            if (_session is { Active: true }) _hotLog.Error("wasapi.stall", "WindowsAudioCaptureService: stall check failed", ex);
        }
        finally
        {
            Volatile.Write(ref _stallCheckRunning, 0);
        }
    }

    // Called with _emitLock held. The handler copies the buffer (IAudioCaptureService contract).
    private void EmitFrame(byte[] frame) => OnAudioFrame?.Invoke(frame, PcmFrameAssembler.BytesPerFrame);

    // ---- Status -------------------------------------------------------------------------------

    private long SetStatus(AudioCaptureStatus status)
    {
        lock (_statusLock)
        {
            if (_status == status) return 0;
            _status = status;
            return ++_statusSeq;
        }
    }

    // Raised outside _lifecycle. _raiseLock + the sequence check keep events in order: an event
    // superseded by a newer status before it was raised is dropped.
    private void RaiseStatus(long seq)
    {
        if (seq == 0) return;
        lock (_raiseLock)
        {
            AudioCaptureStatus status;
            lock (_statusLock)
            {
                if (seq != _statusSeq) return;
                status = _status;
            }

            try { StatusChanged?.Invoke(status); }
            catch (Exception ex) { _hotLog.Error("wasapi.status", "WindowsAudioCaptureService: StatusChanged handler failed", ex); }
        }
    }

    private sealed class Session : IDisposable
    {
        public Session(MMDevice device, WasapiLoopbackCapture capture, PcmFrameAssembler assembler, string formatDescription)
        {
            Device = device;
            Capture = capture;
            Assembler = assembler;
            FormatDescription = formatDescription;
            DeviceName = SafeName(device);
        }

        public MMDevice Device { get; }
        public WasapiLoopbackCapture Capture { get; }
        public PcmFrameAssembler Assembler { get; }
        public string FormatDescription { get; }
        public string DeviceName { get; }
        public volatile bool Active;

        public void Dispose()
        {
            Active = false;
            try { Capture.StopRecording(); } catch { /* already stopped / device gone */ }
            try { Capture.Dispose(); } catch { /* ignore */ }
            try { Device.Dispose(); } catch { /* ignore */ }
            Assembler.Dispose();
        }

        private static string SafeName(MMDevice device)
        {
            try { return device.FriendlyName; } catch { return "unknown device"; }
        }
    }
}
