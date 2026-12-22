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
        lock (_gate)
        {
            if (_started || _disposed) return;
            _started = true;
            _lost = false;
        }

        try
        {
            OpenWatch();
        }
        catch (Exception ex)
        {
            var failure = CapabilityStatus.Unavailable(
                (ex as DisplayUnavailableException)?.Reason ?? UnavailableReason.Error);
            Log.Warning($"clipboard: watching could not start, {failure}: {ex.GetType().Name}: {ex.Message}");
            TryCloseWatch();
            lock (_gate) _started = false; // a later Start may retry
            SetStatus(failure);
            return;
        }

        // The watch may already have ended on its own thread.
        SetStatus(CapabilityStatus.Available, unlessLost: true);
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (!_started) return;
            _started = false;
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

    /// <summary>Reports that a running watch ended by itself.</summary>
    protected void ReportLost(string cause)
    {
        Log.Warning($"clipboard: watching stopped: {cause}");
        lock (_gate) _lost = true;
        SetStatus(CapabilityStatus.Unavailable(UnavailableReason.Error));
    }

    protected void RaiseClipboardChanged(string text)
    {
        try { ClipboardChanged?.Invoke(text); }
        catch (Exception ex) { Log.Warning($"clipboard: ClipboardChanged handler threw: {ex.Message}"); }
    }

    private void SetStatus(CapabilityStatus status, bool unlessLost = false)
    {
        lock (_gate)
        {
            if ((unlessLost && _lost) || _status == status) return;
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
