using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Native;
using Desktop.Services;
using Desktop.Services.Display;

namespace Desktop.Platform.Linux.Helper;

/// <summary>
/// Looks up where a monitor lies on a Wayland desktop. Xwayland, the desktop's X server for older
/// programs, lists the monitors under the names of their connectors. Can be used on any thread.
/// </summary>
/// <param name="read">Lists the monitors, or null when that fails. A test seam.</param>
internal sealed class DesktopMonitors(
    LogService log, Func<IReadOnlyList<(string Name, MonitorArea Area)>?>? read = null)
{
    /// <summary>
    /// Input waits no longer than this. A lookup normally takes a few milliseconds, but Xlib waits
    /// for a frozen server without a limit.
    /// </summary>
    public const int WaitMs = 100;

    /// <summary>The pointer moves many times a second, and monitors are rarely rearranged.</summary>
    private const int KeepMs = 1000;

    private readonly object _sync = new();
    // Null when the last attempt failed.
    private IReadOnlyList<(string Name, MonitorArea Area)>? _monitors;
    private long? _readAtMs;
    private bool _reading;
    private string? _lastProblem;

    public MonitorPlace? Find(string name)
    {
        bool start;
        lock (_sync)
        {
            start = !_reading && (_readAtMs is not { } last || Environment.TickCount64 - last >= KeepMs);
            if (start) _reading = true;
        }
        // Only the one who starts a lookup waits for it. Until it ends, everybody uses the last list.
        if (start && !Task.Factory.StartNew(
                Refresh, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Wait(WaitMs))
            Problem("the desktop takes too long to list its monitors");

        lock (_sync)
        {
            if (_monitors is null) return null;
            var place = Find(name, _monitors);
            if (place is null) Problem($"the shown monitor {name} is not among the {_monitors.Count} of the desktop");
            else _lastProblem = null;
            return place;
        }
    }

    internal static MonitorPlace? Find(string name, IReadOnlyList<(string Name, MonitorArea Area)> monitors)
    {
        MonitorArea? found = null;
        int left = int.MaxValue, top = int.MaxValue, right = int.MinValue, bottom = int.MinValue;
        foreach (var (other, area) in monitors)
        {
            if (area.Width <= 0 || area.Height <= 0) continue;
            if (other == name) found ??= area;
            left = Math.Min(left, area.X);
            top = Math.Min(top, area.Y);
            right = Math.Max(right, area.X + area.Width);
            bottom = Math.Max(bottom, area.Y + area.Height);
        }
        return found is { } monitor
            ? new MonitorPlace(monitor, new MonitorArea(left, top, right - left, bottom - top))
            : null;
    }

    private void Refresh()
    {
        IReadOnlyList<(string, MonitorArea)>? monitors = null;
        try
        {
            monitors = (read ?? Read)();
        }
        catch (Exception ex)
        {
            Problem($"the monitors of the desktop cannot be listed: {ex.GetType().Name}: {ex.Message}");
        }
        lock (_sync)
        {
            _monitors = monitors;
            _readAtMs = Environment.TickCount64;
            _reading = false;
        }
    }

    /// <summary>
    /// Opens a connection every time: Xwayland can stop and start again, and Xlib ends the process
    /// when a connection that is in use breaks.
    /// </summary>
    private IReadOnlyList<(string, MonitorArea)>? Read()
    {
        if (!OperatingSystem.IsLinux()) return null;
        IntPtr display = IntPtr.Zero;
        try
        {
            display = X11Interop.XOpenDisplay(null);
            if (display == IntPtr.Zero)
            {
                Problem("the desktop has no X server that could list its monitors");
                return null;
            }
            X11ErrorGuard.Watch(display);
            return X11PrimaryMonitor.ReadNamed(display, X11Interop.XRootWindow(display, X11Interop.XDefaultScreen(display)));
        }
        finally
        {
            if (display != IntPtr.Zero)
            {
                X11ErrorGuard.Unwatch(display);
                X11Interop.XCloseDisplay(display);
            }
        }
    }

    /// <summary>Asked for every move, so the same problem is written once.</summary>
    private void Problem(string text)
    {
        lock (_sync)
        {
            if (text != _lastProblem) log.Warning($"Screen helper: {text}");
            _lastProblem = text;
        }
    }
}
