using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Services.Clipboard;
using Desktop.Services.Display;

namespace Desktop.Services;

/// <summary>
/// Tells the browser whether some of this device's capabilities work: on every connection request,
/// and on each change until the connection is stopped.
/// </summary>
internal sealed class CapabilityStatusReporter : IDisposable
{
    private readonly string _command;
    private readonly Func<object> _readPayload;
    private readonly Action<Action> _unsubscribe;
    private readonly LogService _log;
    private readonly Func<string, Task> _sendSignal;
    // One message at a time, each reading the status just before it is sent, so the last message
    // is always the current state.
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private volatile bool _active;
    /// <summary>The browser does not know the current status. Guarded by <see cref="_sendLock"/>.</summary>
    private bool _sendFailed;

    private CapabilityStatusReporter(
        string command,
        Func<object> readPayload,
        Action<Action> subscribe,
        Action<Action> unsubscribe,
        LogService log,
        Func<string, Task> sendSignal)
    {
        _command = command;
        _readPayload = readPayload;
        _unsubscribe = unsubscribe;
        _log = log;
        _sendSignal = sendSignal;
        subscribe(OnStatusChanged);
    }

    /// <summary>Reports screen and input as <c>webrtc.display_status</c>.</summary>
    public static CapabilityStatusReporter ForDisplay(
        IDisplayBackend display, LogService log, Func<string, Task> sendSignal) => new(
        "webrtc.display_status",
        () => new { screen = ToWire(display.ScreenStatus), input = ToWire(display.InputStatus) },
        handler => display.StatusChanged += handler,
        handler => display.StatusChanged -= handler,
        log,
        sendSignal);

    /// <summary>Reports the clipboard as <c>webrtc.clipboard_status</c>.</summary>
    public static CapabilityStatusReporter ForClipboard(
        ClipboardSyncService clipboard, LogService log, Func<string, Task> sendSignal) => new(
        "webrtc.clipboard_status",
        () => ToWire(clipboard.Status),
        handler => clipboard.StatusChanged += handler,
        handler => clipboard.StatusChanged -= handler,
        log,
        sendSignal);

    /// <summary>Sends the current status and starts following changes. Never throws.</summary>
    public Task OnConnectionRequestedAsync()
    {
        _active = true;
        return SendAsync();
    }

    /// <summary>Sends the current status if the last message did not get out. Never throws.</summary>
    public Task ResendFailedAsync() => SendAsync(onlyAfterFailure: true);

    /// <summary>Stops following changes until the next connection request.</summary>
    public void OnConnectionStopped() => _active = false;

    public void Dispose()
    {
        _active = false;
        _unsubscribe(OnStatusChanged);
    }

    private void OnStatusChanged() => _ = SendAsync();

    private async Task SendAsync(bool onlyAfterFailure = false)
    {
        await _sendLock.WaitAsync();
        try
        {
            if (!_active || (onlyAfterFailure && !_sendFailed)) return;

            var message = JsonSerializer.Serialize(new { command = _command, payload = _readPayload() });
            _log.Info($"CapabilityStatusReporter: {message}");
            await _sendSignal(message);
            _sendFailed = false;
        }
        catch (Exception ex)
        {
            _sendFailed = true;
            _log.Error($"CapabilityStatusReporter: failed to send {_command}", ex);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private static object ToWire(CapabilityStatus status) => status.WireReason is { } reason
        ? new { state = "unavailable", reason }
        : new { state = "available" };
}
