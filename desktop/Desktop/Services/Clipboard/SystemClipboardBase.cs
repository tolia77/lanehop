using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Desktop.Services.Display;

namespace Desktop.Services.Clipboard;

/// <summary>
/// Lifecycle, status and request queue shared by the system-specific clipboards. A subclass opens and
/// closes its watch, and reads and writes on the thread that owns it; every failure to open ends up in
/// <see cref="Status"/>.
/// </summary>
public abstract class SystemClipboardBase : ISystemClipboard
{
    private readonly object _gate = new();
    private CapabilityStatus _status = CapabilityStatus.Unavailable(UnavailableReason.Error);
    private bool _started;
    private bool _starting;
    private bool _lost;
    private bool _disposed;

    private readonly Queue<Request> _requests = new();
    private Task _changes = Task.CompletedTask;

    /// <summary>Work for the clipboard's thread, and what to do when it can no longer run there.</summary>
    private sealed record Request(Action Run, Action<Exception> Fail);

    protected SystemClipboardBase(LogService log)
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

    /// <summary>
    /// Makes the clipboard's thread call <see cref="RunRequests"/> soon. Called only while the watch
    /// is open, and must not block.
    /// </summary>
    protected abstract void WakeThread();

    /// <summary>Reads the text and completes <paramref name="result"/>, now or later. Runs on the clipboard's thread.</summary>
    protected abstract void ReadText(TaskCompletionSource<string?> result);

    /// <summary>Writes the text or throws. Runs on the clipboard's thread.</summary>
    protected abstract void WriteText(string text);

    public Task<string?> ReadTextAsync() => Post<string?>(ReadText);

    public Task WriteTextAsync(string text) => Post<bool>(result =>
    {
        WriteText(text);
        result.TrySetResult(true);
    });

    private Task<T> Post<T>(Action<TaskCompletionSource<T>> run)
    {
        // A continuation must not run on the clipboard's thread and hold it up.
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (!_status.IsAvailable)
            {
                result.SetException(new InvalidOperationException($"The clipboard is {_status}."));
                return result.Task;
            }

            _requests.Enqueue(new Request(() => run(result), ex => result.TrySetException(ex)));
            WakeThread();
        }

        return result.Task;
    }

    /// <summary>Runs the waiting reads and writes in order. For the clipboard's thread only.</summary>
    protected void RunRequests()
    {
        while (true)
        {
            Request? request;
            lock (_gate)
            {
                if (!_requests.TryDequeue(out request)) return;
            }

            try { request.Run(); }
            catch (Exception ex) { request.Fail(ex); }
        }
    }

    private void FailRequests()
    {
        Request[] left;
        lock (_gate)
        {
            left = _requests.ToArray();
            _requests.Clear();
        }

        foreach (var request in left) request.Fail(new InvalidOperationException("The clipboard was closed."));
    }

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

        // Outside the lock: opening waits for the clipboard's own thread.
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

    /// <summary>False when the clipboard was stopped while it was opening.</summary>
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

        // The status first: from then on no request reaches a watch that is closing.
        SetStatus(CapabilityStatus.Unavailable(UnavailableReason.Error));
        TryCloseWatch();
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
        FailRequests();
    }

    /// <summary>Raises <see cref="ClipboardChanged"/> on a worker thread, after the changes before it.</summary>
    protected void RaiseClipboardChanged(string text)
    {
        lock (_gate)
        {
            _changes = _changes.ContinueWith(_ =>
            {
                try { ClipboardChanged?.Invoke(text); }
                catch (Exception ex) { Log.Warning($"clipboard: ClipboardChanged handler threw: {ex.GetType().Name}"); }
            }, TaskScheduler.Default);
        }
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
        FailRequests();
    }
}
