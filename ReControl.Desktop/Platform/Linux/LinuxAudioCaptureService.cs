using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ReControl.Desktop.Platform.Linux.Audio;
using ReControl.Desktop.Services;
using ReControl.Desktop.Services.Audio;
using ReControl.Desktop.Services.Interfaces;

namespace ReControl.Desktop.Platform.Linux;

/// <summary>
/// Linux system-output capture (Phase 46: ACAP-02, ACAP-03, ACAP-05, ACAP-06). Runs the audio
/// server's own recorder as a child process — <c>parec --device=@DEFAULT_MONITOR@</c> (PulseAudio
/// and PipeWire via pipewire-pulse), else <c>pw-record</c> with <c>stream.capture.sink</c> — and
/// reads raw 48 kHz mono s16le from its stdout. The server resolves the default sink's monitor and
/// converts the format; no package, no P/Invoke.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>No <c>[SupportedOSPlatform]</c>: every OS interaction goes through
/// <see cref="IProcessLauncher"/>, so the state machine is unit-tested on any OS.</item>
/// <item>Availability: <c>pactl info</c> probe; <see cref="Start"/> never throws and is bounded
/// by <see cref="LinuxAudioTimings.StartBudgetMs"/> (R46-05).</item>
/// <item>Silence: <see cref="SilenceGapWatchdog"/> fills gaps, e.g. during recorder restarts (R46-06).</item>
/// <item>Default sink follow: <c>pactl subscribe</c> + debounced recheck (R46-07).</item>
/// <item>Loss: one immediate restart, then a periodic re-probe while started, armed only after a
/// successful capture (R46-08).</item>
/// <item>Freeze: a recorder that stops delivering is killed, which runs the loss path above. The
/// silence filler hides this from the controller's self-heal. Valid only here: parec and pw-record
/// keep sending zeros while the sink is idle, WASAPI sends nothing.</item>
/// <item>Locks: as in <c>WindowsAudioCaptureService</c> — <c>_lifecycle</c> for sessions,
/// <c>_emitLock</c> for frame emission, <c>_raiseLock</c> for ordered StatusChanged events, which
/// are never raised while holding <c>_lifecycle</c>.</item>
/// </list>
/// </remarks>
internal sealed class LinuxAudioCaptureService : IAudioCaptureService
{
    private const int ReadChunkBytes = 3840; // 40 ms at 48 kHz mono s16le
    private const int ExitDrainMs = 500;
    private const int ThreadJoinMs = 500;

    private readonly LogService _log;
    // Hot-path failures are rate-limited so a persistent fault cannot become per-frame
    // logging (Phase 48, R48-08).
    private readonly RateLimitedLog _hotLog;
    private readonly IProcessLauncher _launcher;
    private readonly LinuxAudioToolLocator _locator;
    private readonly LinuxAudioTimings _t;

    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _emitLock = new();
    private readonly object _raiseLock = new();
    private readonly object _statusLock = new();
    private readonly SilenceGapWatchdog _watchdog = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly byte[] _silenceFrame = new byte[PcmFrameAssembler.BytesPerFrame];

    private bool _started;
    private bool _disposed;
    private bool _hasCaptured;
    private long _lastRestartMs = long.MinValue / 2;
    private Session? _session;
    private Timer? _watchdogTimer;
    private Timer? _debounceTimer;
    private Timer? _recoveryTimer;

    private AudioCaptureStatus _status = AudioCaptureStatus.Off;
    private long _statusSeq;

    // Reader/watcher threads still running (Phase 48 R48-07: none may outlive Stop()).
    private readonly ConcurrentDictionary<Thread, byte> _threads = new();

    /// <summary>Test seam: reader/watcher threads that are still alive.</summary>
    internal int LiveThreadCountForTest => _threads.Keys.Count(t => t.IsAlive);

    public LinuxAudioCaptureService(
        LogService log,
        IProcessLauncher? launcher = null,
        LinuxAudioToolLocator? locator = null,
        LinuxAudioTimings? timings = null)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _hotLog = new RateLimitedLog(log);
        _launcher = launcher ?? new SystemProcessLauncher();
        _locator = locator ?? LinuxAudioToolLocator.FromEnvironment();
        _t = timings ?? LinuxAudioTimings.Default;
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
            seq = SetStatus(OpenSessionLocked(restart: false));
        }
        catch (Exception ex)
        {
            _log.Error("LinuxAudioCaptureService: start failed", ex);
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
            _hasCaptured = false;
            _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            DisarmRecoveryLocked();
            CloseSessionLocked();
            seq = SetStatus(AudioCaptureStatus.Off);
        }
        catch (Exception ex)
        {
            _log.Error("LinuxAudioCaptureService: stop failed", ex);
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
        _debounceTimer?.Dispose();
        _debounceTimer = null;
    }

    // ---- Session lifecycle (callers hold _lifecycle) ---------------------------------------

    /// <summary>Probes and spawns; on success installs the session and returns Capturing.</summary>
    private AudioCaptureStatus OpenSessionLocked(bool restart)
    {
        var init = Task.Run(CreateSession);
        if (!init.Wait(_t.StartBudgetMs))
        {
            _log.Warning($"LinuxAudioCaptureService: start exceeded {_t.StartBudgetMs} ms");
            init.ContinueWith(t => t.Result.Session?.Dispose(), TaskScheduler.Default);
            return AudioCaptureStatus.Unavailable(AudioUnavailableReason.StartTimeout);
        }

        var result = init.Result;
        if (result.Session == null)
        {
            // A recorder that cannot start against a reachable server mid-session = device lost.
            var status = restart && result.RecorderStage
                ? AudioCaptureStatus.Unavailable(AudioUnavailableReason.DeviceLost)
                : result.Status;
            LogUnavailable(status, result.Detail);
            return status;
        }

        var session = result.Session;
        _session = session;
        _hasCaptured = true;
        lock (_emitLock)
        {
            _watchdog.Reset(_clock.ElapsedMilliseconds);
            session.Assembler.Reset();
            session.Active = true;
        }
        _watchdogTimer ??= new Timer(OnWatchdogTick, null, _t.WatchdogTickMs, _t.WatchdogTickMs);
        _log.Info(session.Tools.Backend == LinuxCaptureBackend.PulseProtocol
            ? $"LinuxAudioCaptureService: capturing ({session.ServerName}, sink {session.DefaultSink}, backend parec @DEFAULT_MONITOR@)"
            : "LinuxAudioCaptureService: capturing (backend pw-record stream.capture.sink)");
        return AudioCaptureStatus.Capturing;
    }

    private void CloseSessionLocked()
    {
        var session = _session;
        _session = null;

        _watchdogTimer?.Dispose();
        _watchdogTimer = null;

        if (session == null) return;
        // Deactivate under _emitLock: waits for in-flight emission; nothing from this session after.
        lock (_emitLock) session.Active = false;
        session.Dispose();

        // Killing the children closes their pipes, so the loops end; wait (bounded) so no
        // thread outlives Stop() (R48-07). Never join ourselves.
        foreach (var thread in session.TakeThreads())
        {
            if (thread != Thread.CurrentThread && !thread.Join(ThreadJoinMs))
                _log.Warning($"LinuxAudioCaptureService: {thread.Name} did not exit within {ThreadJoinMs} ms");
        }
    }

    private void StartTracked(Session session, string name, Action loop)
    {
        Thread? thread = null;
        thread = new Thread(() =>
        {
            try { loop(); }
            finally { _threads.TryRemove(thread!, out _); }
        })
        {
            IsBackground = true,
            Name = name,
        };
        _threads[thread] = 0;
        session.AddThread(thread);
        thread.Start();
    }

    private CreateResult CreateSession()
    {
        long deadline = _clock.ElapsedMilliseconds + _t.StartBudgetMs - Math.Min(200, _t.StartBudgetMs / 4);
        Session? session = null;
        try
        {
            var tools = _locator.Locate();
            if (tools.Backend == LinuxCaptureBackend.None)
                return CreateResult.Fail(AudioUnavailableReason.NotSupported, "no parec+pactl or pw-record on PATH");

            string? serverName = null;
            string? sink = null;
            if (tools.Backend == LinuxCaptureBackend.PulseProtocol)
            {
                var probe = ProbePactl(tools, deadline);
                if (probe.Reason != null) return CreateResult.Fail(probe.Reason.Value, probe.Detail);
                serverName = probe.Info!.ServerName;
                sink = probe.Info.DefaultSink;
            }

            session = new Session(tools, serverName, sink, new PcmFrameAssembler(PcmFrameAssembler.OutputSampleRate, 1, PcmSampleEncoding.Int16));
            var recorder = StartRecorder(session);

            long remaining = Math.Max(0, deadline - _clock.ElapsedMilliseconds);
            WaitHandle.WaitAny(new[] { recorder.FirstData.WaitHandle, recorder.ExitedSignal.WaitHandle }, (int)remaining);
            if (!recorder.FirstData.IsSet && recorder.Process.HasExited)
            {
                recorder.Process.WaitForExit(ExitDrainMs);
                var tail = recorder.Process.StderrTail;
                session.Dispose();
                return CreateResult.FailRecorder(LinuxAudioStderrClassifier.Classify(tail),
                    $"recorder exited ({recorder.Process.ExitCode}): {string.Join(" | ", tail)}");
            }

            if (tools.Backend == LinuxCaptureBackend.PulseProtocol) StartWatcher(session);
            return new CreateResult(session, AudioCaptureStatus.Capturing, false, null);
        }
        catch (ToolNotFoundException ex)
        {
            session?.Dispose();
            return CreateResult.Fail(AudioUnavailableReason.NotSupported, ex.Message);
        }
        catch (Exception ex)
        {
            session?.Dispose();
            _log.Error("LinuxAudioCaptureService: capture initialization failed", ex);
            return CreateResult.Fail(AudioUnavailableReason.Error, null);
        }
    }

    private ProbeResult ProbePactl(LinuxAudioTools tools, long deadline)
    {
        var (file, args) = LinuxCaptureCommand.PactlInfo(tools);
        using var p = _launcher.Start(file, args, LinuxCaptureCommand.Env);
        int timeout = (int)Math.Clamp(deadline - _clock.ElapsedMilliseconds, 0, _t.PactlInfoTimeoutMs);

        var read = Task.Run(() =>
        {
            using var reader = new StreamReader(p.Stdout);
            return reader.ReadToEnd();
        });
        if (!read.Wait(timeout) || !p.WaitForExit(Math.Max(1, timeout)))
        {
            p.Kill();
            return new ProbeResult(null, AudioUnavailableReason.AudioServiceUnavailable, $"pactl info timed out after {timeout} ms");
        }

        var stderr = string.Join(" | ", p.StderrTail);
        if (p.ExitCode != 0)
        {
            var reason = LinuxAudioStderrClassifier.Classify(p.StderrTail);
            if (reason == AudioUnavailableReason.Error) reason = AudioUnavailableReason.AudioServiceUnavailable;
            return new ProbeResult(null, reason, $"pactl info exited {p.ExitCode}: {stderr}");
        }

        var info = PactlInfoParser.Parse(read.Result);
        if (info == null)
            return new ProbeResult(null, AudioUnavailableReason.AudioServiceUnavailable, "pactl info returned no server name");
        if (info.DefaultSink == null)
            return new ProbeResult(info, AudioUnavailableReason.NoDevice, $"{info.ServerName} has no default sink");
        return new ProbeResult(info, null, null);
    }

    private Recorder StartRecorder(Session session)
    {
        var (file, args) = LinuxCaptureCommand.Recorder(session.Tools);
        var recorder = new Recorder(_launcher.Start(file, args, LinuxCaptureCommand.Env));
        session.Recorder = recorder;
        recorder.Process.Exited += () =>
        {
            recorder.ExitedSignal.Set();
            OnRecorderExited(session, recorder);
        };
        if (recorder.Process.HasExited) recorder.ExitedSignal.Set();

        StartTracked(session, "linux-audio-reader", () => ReadLoop(session, recorder));
        return recorder;
    }

    // ---- Reader / emission (_emitLock) ------------------------------------------------------

    private void ReadLoop(Session session, Recorder recorder)
    {
        var buffer = new byte[ReadChunkBytes];
        try
        {
            while (true)
            {
                int n = recorder.Process.Stdout.Read(buffer, 0, buffer.Length);
                if (n <= 0) break;
                recorder.FirstData.Set();
                lock (_emitLock)
                {
                    long now = _clock.ElapsedMilliseconds;
                    recorder.LastDataMs = now; // also while the session is still opening
                    if (!session.Active || recorder.Closing || !ReferenceEquals(session.Recorder, recorder)) continue;
                    _watchdog.NoteData(now);
                    session.Assembler.Push(buffer.AsSpan(0, n), EmitFrame);
                }
            }
        }
        catch (Exception ex)
        {
            if (!recorder.Closing) _hotLog.Error("linux.reader", "LinuxAudioCaptureService: reading captured audio failed", ex);
        }
    }

    private void OnWatchdogTick(object? state)
    {
        try
        {
            Recorder? frozen = null;
            long stalledMs = 0;
            lock (_emitLock)
            {
                if (_session is not { Active: true } session) return;
                long now = _clock.ElapsedMilliseconds;
                int due = _watchdog.SilenceFramesDue(now);
                for (int i = 0; i < due; i++) EmitFrame(_silenceFrame);

                if (session.Recorder is { Closing: false, LastDataMs: { } last } recorder && now - last >= _t.RecorderStallMs)
                {
                    recorder.LastDataMs = null; // act once per recorder
                    frozen = recorder;
                    stalledMs = now - last;
                }
            }

            if (frozen == null) return;
            _log.Warning($"LinuxAudioCaptureService: no data from the recorder for {stalledMs} ms, replacing it");
            Task.Run(frozen.Process.Kill); // waits for the exit; OnRecorderExited does the restart
        }
        catch (Exception ex)
        {
            _hotLog.Error("linux.watchdog", "LinuxAudioCaptureService: silence watchdog failed", ex);
        }
    }

    // Called with _emitLock held. A throwing handler must not kill the reader thread.
    private void EmitFrame(byte[] frame)
    {
        try
        {
            OnAudioFrame?.Invoke(frame, PcmFrameAssembler.BytesPerFrame);
        }
        catch (Exception ex)
        {
            _hotLog.Error("linux.frame", "LinuxAudioCaptureService: audio frame handler failed", ex);
        }
    }

    // ---- Default-sink follow (R46-07) -------------------------------------------------------

    private void StartWatcher(Session session)
    {
        var (file, args) = LinuxCaptureCommand.PactlSubscribe(session.Tools);
        IChildProcess watcher;
        try
        {
            watcher = _launcher.Start(file, args, LinuxCaptureCommand.Env);
        }
        catch (Exception ex)
        {
            _log.Warning($"LinuxAudioCaptureService: pactl subscribe unavailable, default-sink changes will not be followed ({ex.Message})");
            return;
        }

        session.Watcher = watcher;
        watcher.Exited += () => OnWatcherExited(session, watcher);
        StartTracked(session, "linux-audio-watch", () => WatchLoop(session, watcher));
    }

    private void WatchLoop(Session session, IChildProcess watcher)
    {
        try
        {
            using var reader = new StreamReader(watcher.Stdout);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (session.Closing) break;
                var e = PulseSubscribeEventParser.Parse(line);
                if (e == null || !PulseSubscribeEventParser.TriggersSinkRecheck(e)) continue;
                _debounceTimer ??= new Timer(_ => RecheckDefaultSink(), null, Timeout.Infinite, Timeout.Infinite);
                _debounceTimer.Change(_t.DebounceMs, Timeout.Infinite);
            }
        }
        catch (Exception ex)
        {
            if (!session.Closing) _log.Error("LinuxAudioCaptureService: reading pactl subscribe failed", ex);
        }
    }

    private void RecheckDefaultSink()
    {
        long seq = 0;
        try
        {
            _lifecycle.Wait();
            try
            {
                var session = _session;
                if (!_started || _disposed || session == null || session.Tools.Backend != LinuxCaptureBackend.PulseProtocol) return;

                var probe = ProbePactl(session.Tools, _clock.ElapsedMilliseconds + _t.PactlInfoTimeoutMs);
                if (probe.Reason != null)
                {
                    LogUnavailable(AudioCaptureStatus.Unavailable(probe.Reason.Value), probe.Detail);
                    CloseSessionLocked();
                    seq = SetStatus(AudioCaptureStatus.Unavailable(probe.Reason.Value));
                    ArmRecoveryLocked();
                    return;
                }

                var newSink = probe.Info!.DefaultSink;
                if (newSink == session.DefaultSink) return;

                _log.Info($"LinuxAudioCaptureService: default sink changed {session.DefaultSink} → {newSink}, restarting recorder");
                session.DefaultSink = newSink;
                var old = session.Recorder;
                if (old != null) old.Closing = true;
                lock (_emitLock) session.Assembler.Reset();
                old?.Process.Dispose();
                StartRecorder(session); // @DEFAULT_MONITOR@ resolves again; the watchdog covers the gap
            }
            finally
            {
                _lifecycle.Release();
            }
        }
        catch (Exception ex)
        {
            _log.Error("LinuxAudioCaptureService: default-sink recheck failed", ex);
        }

        RaiseStatus(seq);
    }

    // ---- Loss and recovery (R46-08) ---------------------------------------------------------

    private void OnRecorderExited(Session session, Recorder recorder)
    {
        if (recorder.Closing || session.Closing) return;

        // Leave the exit callback before touching the lifecycle.
        Task.Run(() =>
        {
            long seq = 0;
            try
            {
                _lifecycle.Wait();
                try
                {
                    if (!_started || !ReferenceEquals(_session, session) || !ReferenceEquals(session.Recorder, recorder)) return;
                    recorder.Process.WaitForExit(ExitDrainMs);
                    _log.Warning($"LinuxAudioCaptureService: recorder exited unexpectedly ({recorder.Process.ExitCode}): {string.Join(" | ", recorder.Process.StderrTail)}");

                    CloseSessionLocked();
                    long now = _clock.ElapsedMilliseconds;
                    if (now - _lastRestartMs < _t.MinRestartSpacingMs)
                    {
                        seq = SetStatus(AudioCaptureStatus.Unavailable(AudioUnavailableReason.DeviceLost));
                        ArmRecoveryLocked();
                        return;
                    }

                    _lastRestartMs = now;
                    var status = OpenSessionLocked(restart: true);
                    seq = SetStatus(status);
                    if (status.State != AudioCaptureState.Capturing) ArmRecoveryLocked();
                }
                finally
                {
                    _lifecycle.Release();
                }
            }
            catch (Exception ex)
            {
                _log.Error("LinuxAudioCaptureService: handling recorder exit failed", ex);
            }

            RaiseStatus(seq);
        });
    }

    private void OnWatcherExited(Session session, IChildProcess watcher)
    {
        if (session.Closing) return;

        Task.Run(() =>
        {
            long seq = 0;
            try
            {
                _lifecycle.Wait();
                try
                {
                    if (!_started || !ReferenceEquals(_session, session) || !ReferenceEquals(session.Watcher, watcher)) return;
                    _log.Warning("LinuxAudioCaptureService: pactl subscribe exited — audio server gone");
                    CloseSessionLocked();
                    seq = SetStatus(AudioCaptureStatus.Unavailable(AudioUnavailableReason.AudioServiceUnavailable));
                    ArmRecoveryLocked();
                }
                finally
                {
                    _lifecycle.Release();
                }
            }
            catch (Exception ex)
            {
                _log.Error("LinuxAudioCaptureService: handling pactl subscribe exit failed", ex);
            }

            RaiseStatus(seq);
        });
    }

    private void ArmRecoveryLocked()
    {
        if (!_started || !_hasCaptured) return; // a failed first start is retried by the operator
        _recoveryTimer ??= new Timer(_ => OnRecoveryTick(), null, Timeout.Infinite, Timeout.Infinite);
        _recoveryTimer.Change(_t.RecoveryIntervalMs, _t.RecoveryIntervalMs);
    }

    private void DisarmRecoveryLocked()
    {
        _recoveryTimer?.Dispose();
        _recoveryTimer = null;
    }

    private void OnRecoveryTick()
    {
        long seq = 0;
        try
        {
            if (!_lifecycle.Wait(0)) return; // busy — try again next tick
            try
            {
                if (!_started || _disposed || _session != null)
                {
                    if (_session != null) DisarmRecoveryLocked();
                    return;
                }

                var status = OpenSessionLocked(restart: true);
                seq = SetStatus(status);
                if (status.State == AudioCaptureState.Capturing)
                {
                    _log.Info("LinuxAudioCaptureService: capture recovered");
                    DisarmRecoveryLocked();
                }
            }
            finally
            {
                _lifecycle.Release();
            }
        }
        catch (Exception ex)
        {
            _log.Error("LinuxAudioCaptureService: recovery attempt failed", ex);
        }

        RaiseStatus(seq);
    }

    // ---- Status -------------------------------------------------------------------------------

    private void LogUnavailable(AudioCaptureStatus status, string? detail)
    {
        if (status.State != AudioCaptureState.Unavailable) return;
        _log.Info($"LinuxAudioCaptureService: unavailable: {status.Reason}{(string.IsNullOrEmpty(detail) ? "" : " — " + detail)}");
    }

    private long SetStatus(AudioCaptureStatus status)
    {
        lock (_statusLock)
        {
            if (_status == status) return 0;
            _status = status;
            return ++_statusSeq;
        }
    }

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
            catch (Exception ex) { _hotLog.Error("linux.status", "LinuxAudioCaptureService: StatusChanged handler failed", ex); }
        }
    }

    // ---- Types --------------------------------------------------------------------------------

    private sealed record CreateResult(Session? Session, AudioCaptureStatus Status, bool RecorderStage, string? Detail)
    {
        public static CreateResult Fail(AudioUnavailableReason reason, string? detail) =>
            new(null, AudioCaptureStatus.Unavailable(reason), false, detail);

        public static CreateResult FailRecorder(AudioUnavailableReason reason, string? detail) =>
            new(null, AudioCaptureStatus.Unavailable(reason), true, detail);
    }

    private sealed record ProbeResult(PactlInfo? Info, AudioUnavailableReason? Reason, string? Detail);

    private sealed class Recorder
    {
        public Recorder(IChildProcess process) => Process = process;

        public IChildProcess Process { get; }
        public ManualResetEventSlim FirstData { get; } = new();
        public ManualResetEventSlim ExitedSignal { get; } = new();
        public volatile bool Closing;

        /// <summary>When real data last arrived; null before the first bytes. Guarded by _emitLock.</summary>
        public long? LastDataMs;
    }

    private sealed class Session : IDisposable
    {
        public Session(LinuxAudioTools tools, string? serverName, string? defaultSink, PcmFrameAssembler assembler)
        {
            Tools = tools;
            ServerName = serverName;
            DefaultSink = defaultSink;
            Assembler = assembler;
        }

        public LinuxAudioTools Tools { get; }
        public string? ServerName { get; }
        public string? DefaultSink { get; set; }
        public PcmFrameAssembler Assembler { get; }
        public volatile Recorder? Recorder;
        public volatile IChildProcess? Watcher;
        public volatile bool Active;
        public volatile bool Closing;
        private readonly List<Thread> _threads = new();

        public void AddThread(Thread thread)
        {
            lock (_threads) _threads.Add(thread);
        }

        public Thread[] TakeThreads()
        {
            lock (_threads)
            {
                var all = _threads.ToArray();
                _threads.Clear();
                return all;
            }
        }

        public void Dispose()
        {
            Closing = true;
            Active = false;
            var recorder = Recorder;
            if (recorder != null)
            {
                recorder.Closing = true;
                try { recorder.Process.Dispose(); } catch { /* ignore */ }
            }
            try { Watcher?.Dispose(); } catch { /* ignore */ }
            Assembler.Dispose();
        }
    }
}
