using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Desktop.Services.Display;

/// <summary>
/// Tells the browser whether this device's screen and input work, as <c>webrtc.display_status</c>:
/// on every connection request, and on each change until the connection is stopped.
/// </summary>
internal sealed class DisplayStatusReporter : IDisposable
{
    private readonly IDisplayBackend _display;
    private readonly LogService _log;
    private readonly Func<string, Task> _sendSignal;
    // One message at a time, each reading the status just before it is sent, so the last message
    // is always the current state.
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private volatile bool _active;

    public DisplayStatusReporter(IDisplayBackend display, LogService log, Func<string, Task> sendSignal)
    {
        _display = display;
        _log = log;
        _sendSignal = sendSignal;
        _display.StatusChanged += OnStatusChanged;
    }

    /// <summary>Sends the current status and starts following changes. Never throws.</summary>
    public Task OnConnectionRequestedAsync()
    {
        _active = true;
        return SendAsync();
    }

    /// <summary>Stops following changes until the next connection request.</summary>
    public void OnConnectionStopped() => _active = false;

    public void Dispose()
    {
        _active = false;
        _display.StatusChanged -= OnStatusChanged;
    }

    private void OnStatusChanged() => _ = SendAsync();

    private async Task SendAsync()
    {
        await _sendLock.WaitAsync();
        try
        {
            if (!_active) return;

            var screen = _display.ScreenStatus;
            var input = _display.InputStatus;
            _log.Info($"DisplayStatusReporter: screen {screen}, input {input}");
            await _sendSignal(JsonSerializer.Serialize(new
            {
                command = "webrtc.display_status",
                payload = new { screen = ToWire(screen), input = ToWire(input) },
            }));
        }
        catch (Exception ex)
        {
            _log.Error("DisplayStatusReporter: failed to send display status", ex);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private static object ToWire(DisplayPartStatus status) => status.WireReason is { } reason
        ? new { state = "unavailable", reason }
        : new { state = "available" };
}
