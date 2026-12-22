using System;

namespace Desktop.Services.Clipboard;

/// <summary>Stands in where the clipboard cannot be watched, and carries the reason.</summary>
public sealed class UnavailableClipboardWatcher(UnavailableReason reason) : IClipboardWatcher
{
    public CapabilityStatus Status { get; } = CapabilityStatus.Unavailable(reason);

    public event Action? StatusChanged { add { } remove { } }
    public event Action<string>? ClipboardChanged { add { } remove { } }

    public void Start()
    {
    }

    public void Stop()
    {
    }

    public void Dispose()
    {
    }
}
