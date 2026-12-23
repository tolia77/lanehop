using System;
using Desktop.Services.Display;

namespace Desktop.Services.Clipboard;

/// <summary>
/// Lifecycle and status shared by the system-specific watchers. A subclass only opens and closes its
/// watch; every failure to do so ends up in <see cref="Status"/>.
/// </summary>
public abstract class ClipboardWatcherBase : IClipboardWatcher
{
    private readonly object _gate = new();
    private CapabilityStatus _status = CapabilityStatus.Unavailable(UnavailableReason.Error);
    private bool _started;
    private bool _starting;
    private bool _lost;
    private bool _disposed;

    protected ClipboardWatcherBase(LogService log)
    {
        Log = log ?? throw new ArgumentNullException(nameof(log));
    }

    protected LogService Log { get; }

    public CapabilityStatus Status
    {
        get { lock (_gate) return _status; }
    }

    public event Action? StatusChanged;
    public event Action<string>? ClipboardChanged;

    /// <summary>
    /// Opens the watch or throws; <see cref="DisplayUnavailableException"/> carries a specific
    /// reason, anything else counts as an error.
    /// </summary>
    protected abstract void OpenWatch();

    /// <summary>Releases whatever is open, including after a half-finished <see cref="OpenWatch"/>.</summary>
    protected abstract void CloseWatch();

    public void Start()
    {
        bool reopening;
        lock (_gate)
        {
            if (_disposed || _starting || (_started && !_lost)) return;
            reopening = _started;
            _started = true;
            _starting = true;
        }

        // A lost watch still holds its resources. It could not release them itself: closing waits
        // for the thread that reported the loss.
        if (reopening) TryCloseWatch();
        lock (_gate) _lost = false;

        // Outside the lock: opening may wait for the UI thread.
        var outcome = CapabilityStatus.Available;
        try
        {
            OpenWatch();
        }
        catch (Exception ex)
        {
            outcome = CapabilityStatus.Unavailable(
                (ex as DisplayUnavailableException)?.Reason ?? UnavailableReason.Error);
            Log.Warning($"clipboard: watching could not start, {outcome}: {ex.GetType().Name}: {ex.Message}");
        }

        if (outcome.IsAvailable && TryFinishStart()) return;

        TryCloseWatch();
        SetStatus(outcome.IsAvailable ? CapabilityStatus.Unavailable(UnavailableReason.Error) : outcome, () =>
        {
            _starting = false;
            _started = false; // a later Start may retry
        });
    }

    /// <summary>False when the watcher was stopped while it was opening.</summary>
    private bool TryFinishStart()
    {
        bool available;
        lock (_gate)
        {
            if (!_started) return false;
            _starting = false;
            // The watch may already have ended on its own thread.
            available = !_lost && _status != CapabilityStatus.Available;
            if (available) _status = CapabilityStatus.Available;
        }

        if (available) StatusChanged?.Invoke();
        return true;
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (!_started) return;
            _started = false;
            if (_starting) return; // Start closes the watch once it is done opening it
        }

        TryCloseWatch();
        SetStatus(CapabilityStatus.Unavailable(UnavailableReason.Error));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        Stop();
    }

    /// <summary>Reports that a running watch ended by itself. A later <see cref="Start"/> reopens it.</summary>
    protected void ReportLost(string cause)
    {
        Log.Warning($"clipboard: watching stopped: {cause}");
        SetStatus(CapabilityStatus.Unavailable(UnavailableReason.Error), () => _lost = true);
    }

    protected void RaiseClipboardChanged(string text)
    {
        try { ClipboardChanged?.Invoke(text); }
        catch (Exception ex) { Log.Warning($"clipboard: ClipboardChanged handler threw: {ex.Message}"); }
    }

    /// <summary>
    /// Changes the status together with the state it follows from, so that a start on another thread
    /// never sees one without the other.
    /// </summary>
    private void SetStatus(CapabilityStatus status, Action? changeState = null)
    {
        lock (_gate)
        {
            changeState?.Invoke();
            if (_status == status) return;
            _status = status;
        }

        StatusChanged?.Invoke();
    }

    private void TryCloseWatch()
    {
        try { CloseWatch(); }
        catch (Exception ex) { Log.Warning($"clipboard: closing the watch failed: {ex.GetType().Name}: {ex.Message}"); }
    }
}
