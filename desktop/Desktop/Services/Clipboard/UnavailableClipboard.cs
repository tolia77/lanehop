using System;
using System.Threading.Tasks;

namespace Desktop.Services.Clipboard;

/// <summary>Stands in where the clipboard cannot be used, and carries the reason.</summary>
public sealed class UnavailableClipboard(UnavailableReason reason) : ISystemClipboard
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

    public Task<string?> ReadTextAsync() => Task.FromException<string?>(Failure());

    public Task WriteTextAsync(string text) => Task.FromException(Failure());

    public void Dispose()
    {
    }

    private InvalidOperationException Failure() => new($"The clipboard is {Status}.");
}
