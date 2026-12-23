using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using Desktop.Services;
using Desktop.Services.Interfaces;

namespace Desktop.Platform.Windows;

/// <summary>
/// A named event: whoever creates it is the running copy, and setting it asks for the window.
/// Windows removes it when the process ends.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsSingleInstance(LogService log) : ISingleInstance
{
    // "Local\" limits the name to one user session. The id is the installer's AppId.
    private const string EventName = @"Local\{AC21D941-1FA0-4769-9349-FD8C560A2F0E}";
    private const int AnyProcess = -1;

    private EventWaitHandle? _event;
    private RegisteredWaitHandle? _wait;

    public bool TryClaim()
    {
        try
        {
            _event = new EventWaitHandle(false, EventResetMode.AutoReset, EventName, out var isFirst);
            return isFirst;
        }
        catch (UnauthorizedAccessException)
        {
            // It exists, made by a copy that runs as administrator.
            log.Warning("Single instance: the running copy has higher rights, so its window cannot be opened from here");
            return false;
        }
        catch (Exception ex)
        {
            log.Warning($"Single instance: could not check for a running copy: {ex.GetType().Name}: {ex.Message}");
            return true;
        }
    }

    public void ActivateRunningCopy()
    {
        try
        {
            // Windows lets only the program the user just launched come to the front, and that is
            // this one, so it passes the right on.
            AllowSetForegroundWindow(AnyProcess);
            _event?.Set();
        }
        catch (Exception ex)
        {
            log.Warning($"Single instance: could not reach the running copy: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public void OnActivationRequested(Action callback)
    {
        if (_event is null) return;

        _wait = ThreadPool.RegisterWaitForSingleObject(_event, (_, _) =>
        {
            try { callback(); }
            catch (Exception ex) { log.Error("Single instance: could not show the window", ex); }
        }, null, Timeout.Infinite, executeOnlyOnce: false);
    }

    public void Dispose()
    {
        _wait?.Unregister(null);
        _event?.Dispose();
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);
}
