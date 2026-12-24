using System;
using System.Threading.Tasks;

namespace Desktop.Services.Clipboard;

/// <summary>
/// This device's clipboard: reads and writes its text, watches it for new text, and says whether
/// that works. Needs no window.
///
/// Process-wide singleton: started once at app start, before anyone is signed in.
/// </summary>
public interface ISystemClipboard : IDisposable
{
    /// <summary>
    /// Available only while the clipboard is being watched. Reading and writing fail otherwise.
    /// </summary>
    CapabilityStatus Status { get; }

    /// <summary>Raised after <see cref="Status"/> changed, on any thread.</summary>
    event Action? StatusChanged;

    /// <summary>
    /// Raised when another program changes the clipboard text, with the text as the system returned
    /// it. Raised on a worker thread, one change at a time and in order.
    /// </summary>
    event Action<string>? ClipboardChanged;

    /// <summary>
    /// Begins watching, or begins again after an earlier start failed or the watch ended by itself.
    /// Does nothing while watching. May be called from any thread.
    /// Never throws because watching cannot start: <see cref="Status"/> says why.
    /// </summary>
    void Start();

    /// <summary>Stops watching and releases system resources. Safe to call twice.</summary>
    void Stop();

    /// <summary>The current text, or null when there is none. The task fails when it cannot be read.</summary>
    Task<string?> ReadTextAsync();

    /// <summary>
    /// Replaces the clipboard with this text. Writes happen in the order of the calls. The task fails
    /// when the text was not written.
    /// </summary>
    Task WriteTextAsync(string text);
}
