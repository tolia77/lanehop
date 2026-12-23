using Desktop.Services;
using Desktop.Services.Clipboard;

namespace Desktop.Tests.Clipboard;

/// <summary>Watcher whose status and clipboard changes the test controls; works unless told otherwise.</summary>
internal sealed class FakeClipboardWatcher : IClipboardWatcher
{
    public CapabilityStatus Status { get; private set; } = CapabilityStatus.Available;
    public event Action? StatusChanged;
    public event Action<string>? ClipboardChanged;

    public int StartCalls { get; private set; }
    public Exception? StartFailure { get; set; }
    /// <summary>What a start changes the status to; nothing when null.</summary>
    public CapabilityStatus? StartOutcome { get; set; }
    public int StatusListeners => StatusChanged?.GetInvocationList().Length ?? 0;

    public void Start()
    {
        StartCalls++;
        if (StartFailure is not null) throw StartFailure;
        if (StartOutcome is { } outcome) Change(outcome);
    }

    public void Stop() { }
    public void Dispose() { }

    public void Raise(string text) => ClipboardChanged?.Invoke(text);

    public void Change(CapabilityStatus status)
    {
        Status = status;
        StatusChanged?.Invoke();
    }
}
