using Desktop.Services;
using Desktop.Services.Clipboard;

namespace Desktop.Tests.Clipboard;

/// <summary>
/// Clipboard whose text, status and changes the test controls; works unless told otherwise. A write
/// raises no change, like the real ones.
/// </summary>
internal sealed class FakeClipboard : ISystemClipboard
{
    public CapabilityStatus Status { get; private set; } = CapabilityStatus.Available;
    public event Action? StatusChanged;
    public event Action<string>? ClipboardChanged;

    public int StartCalls { get; private set; }
    public Exception? StartFailure { get; set; }
    /// <summary>What a start changes the status to; nothing when null.</summary>
    public CapabilityStatus? StartOutcome { get; set; }
    public int StatusListeners => StatusChanged?.GetInvocationList().Length ?? 0;
    public bool Disposed { get; private set; }
    public Action? OnDispose { get; set; }

    /// <summary>What the device's clipboard holds.</summary>
    public string? Text { get; set; }
    public int Reads { get; private set; }
    public List<string> Writes { get; } = [];
    public Exception? WriteFailure { get; set; }
    /// <summary>Runs at the start of every read.</summary>
    public Action? OnRead { get; set; }

    public void Start()
    {
        StartCalls++;
        if (StartFailure is not null) throw StartFailure;
        if (StartOutcome is { } outcome) Change(outcome);
    }

    public void Stop() { }
    public void Dispose()
    {
        Disposed = true;
        OnDispose?.Invoke();
    }

    public Task<string?> ReadTextAsync()
    {
        Reads++;
        OnRead?.Invoke();
        return Task.FromResult(Text);
    }

    public Task WriteTextAsync(string text)
    {
        if (WriteFailure is not null) return Task.FromException(WriteFailure);
        Writes.Add(text);
        Text = text;
        return Task.CompletedTask;
    }

    public void Raise(string text) => ClipboardChanged?.Invoke(text);

    public void Change(CapabilityStatus status)
    {
        Status = status;
        StatusChanged?.Invoke();
    }
}
