using System;
using System.Threading;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Interfaces;
using Desktop.Services.Video;

namespace Desktop.Platform.Linux.Helper;

/// <summary>
/// Screen, mouse and keyboard through the root service of the optional helper package. The service
/// can come and go while the app runs, so the backend keeps trying.
/// </summary>
internal sealed class HelperDisplayBackend : IDisplayBackend
{
    /// <summary>Well below <see cref="WatchedScreen.MaxPauseMs"/>, so that attempts count as one row.</summary>
    private const int AttemptSpacingMs = 500;

    private readonly HelperScreen _source;
    private readonly WatchedScreen _screen;
    private readonly HelperInput _input;
    private readonly LogService _log;
    private readonly ManualResetEventSlim _stop = new();
    private readonly Thread _watcher;
    private bool _disposed;

    public HelperDisplayBackend(
        string name, HelperScreen source, HelperClient inputClient, FindMonitor findMonitor,
        DesktopTypist typist, InputGate gate, bool helperSeen, LogService log)
    {
        Name = name;
        _source = source;
        _log = log;
        var untilSeen = helperSeen ? UnavailableReason.NoPicture : UnavailableReason.HelperMissing;
        _screen = new WatchedScreen(source, power: null, log, unavailableUntilSeen: untilSeen);
        _input = new HelperInput(inputClient, untilSeen, log);
        Keyboard = new HelperKeyboardService(_input, typist, gate, log);
        Mouse = new HelperMouseService(
            _input, () => source.Shown, () => _screen.Status.Reason == UnavailableReason.NoPicture, findMonitor);
        _watcher = new Thread(Watch) { IsBackground = true, Name = "screen helper watcher" };
        _watcher.Start();
    }

    public string Name { get; }
    public CapabilityStatus ScreenStatus => _screen.Status;

    public CapabilityStatus InputStatus => _input.Status;

    public bool MayRecover => true;

    public event Action? StatusChanged
    {
        add
        {
            _screen.StatusChanged += value;
            _input.StatusChanged += value;
        }
        remove
        {
            _screen.StatusChanged -= value;
            _input.StatusChanged -= value;
        }
    }

    public IScreenCaptureService Screen => _screen;
    public IKeyboardService Keyboard { get; }
    public IMouseService Mouse { get; }

    /// <summary>
    /// Keeps the status right while nobody watches the screen. An unavailable screen becomes
    /// available only through a picture; a served one is only asked whether that is still so. Once
    /// the answer is no, only pictures are tried until one succeeds: a check that waits in vain in
    /// between would stretch the pause beyond <see cref="WatchedScreen.MaxPauseMs"/>.
    /// </summary>
    private void Watch()
    {
        int wait = 0;
        bool served = false;
        while (!_stop.Wait(wait))
        {
            wait = AttemptSpacingMs;
            try
            {
                // A viewer is taking pictures, which keeps the status right as well.
                if (Environment.TickCount64 - _source.LastCaptureMs < AttemptSpacingMs / 2) continue;
                if (served && _screen.Status.IsAvailable && _source.IsServed()) continue;
                served = false; // also when the capture throws
                served = _screen.Capture().Outcome != ScreenCaptureOutcome.Lost;
            }
            catch (Exception ex)
            {
                _log.Error("Screen helper: watching failed", ex);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stop.Set();
        _input.Dispose();
        // Every step of the watcher ends within the helper's reply timeout.
        if (_watcher.Join(TimeSpan.FromSeconds(3))) _stop.Dispose();
        _screen.Dispose();
    }
}
