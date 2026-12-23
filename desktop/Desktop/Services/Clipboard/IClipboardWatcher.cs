using System;

namespace Desktop.Services.Clipboard;

/// <summary>
/// Watches this device's clipboard for new text, and says whether it can.
///
/// Read-only: it raises <see cref="ClipboardChanged"/> with the current text and never writes back.
/// <see cref="ClipboardSyncService"/> writes received text itself, so there is a single write path.
///
/// Process-wide singleton: started once at app start, before anyone is signed in.
/// </summary>
public interface IClipboardWatcher : IDisposable
{
    /// <summary>Available only while the clipboard is being watched.</summary>
    CapabilityStatus Status { get; }

    /// <summary>Raised after <see cref="Status"/> changed, on any thread.</summary>
    event Action? StatusChanged;

    /// <summary>
    /// Raised when the clipboard text changes, with the text as the system returned it. Raised on a
    /// worker thread; handlers must switch to the UI thread before using UI APIs.
    /// </summary>
    event Action<string>? ClipboardChanged;

    /// <summary>
    /// Begins watching, or begins again after an earlier start failed or the watch ended by itself.
    /// Does nothing while watching. May be called from any thread, and may wait for the UI thread.
    /// Never throws because watching cannot start: <see cref="Status"/> says why.
    /// </summary>
    void Start();

    /// <summary>Stops watching and releases system resources. Safe to call twice.</summary>
    void Stop();
}
