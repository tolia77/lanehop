using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Desktop.Native;
using Desktop.Services;
using Desktop.Services.Display;

namespace Desktop.Platform.Linux;

/// <summary>
/// Finds the primary monitor. Capture and pointer both use it, so a click always lands on the
/// monitor that is shown. Asks the X server every time: it is one local round trip.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class X11PrimaryMonitor
{
    private readonly IntPtr _display;
    private readonly IntPtr _rootWindow;
    private readonly bool _hasMonitorList;
    private readonly ShownMonitor _shown = new();

    public X11PrimaryMonitor(LogService log, IntPtr display, IntPtr rootWindow)
    {
        _display = display;
        _rootWindow = rootWindow;
        _hasMonitorList = HasMonitorList(display);
        if (!_hasMonitorList)
            log.Warning("X11PrimaryMonitor: the X server lists no monitors, using the whole screen");
    }

    /// <summary>
    /// The monitor to take pictures of. Null when the X server did not answer, or when it listed a
    /// monitor before and lists none now.
    /// </summary>
    public MonitorArea? ReadForCapture() =>
        Query() is var (monitors, wholeScreen) ? _shown.Choose(monitors, wholeScreen) : null;

    /// <summary>
    /// The monitor to move the pointer on: the whole screen while no monitor is listed, because
    /// moving the pointer can bring one back. Null when the X server did not answer.
    /// </summary>
    public MonitorArea? ReadForPointer() =>
        Query() is var (monitors, wholeScreen) ? MonitorArea.Choose(monitors, wholeScreen) : null;

    private ((MonitorArea, bool)[] Monitors, MonitorArea WholeScreen)? Query()
    {
        X11ErrorGuard.Install();
        if (X11Interop.XGetGeometry(
                _display, _rootWindow, out _, out _, out _, out uint width, out uint height, out _, out _) == 0)
            return null;

        return (ReadMonitors(), new MonitorArea(0, 0, (int)width, (int)height));
    }

    private (MonitorArea, bool)[] ReadMonitors() => _hasMonitorList
        ? ReadList(_display, _rootWindow, info => (AreaOf(info), info.primary != 0))
        : [];

    /// <summary>All monitors with the names of their connectors. Empty when the X server lists none.</summary>
    public static (string Name, MonitorArea Area)[] ReadNamed(IntPtr display, IntPtr rootWindow) => HasMonitorList(display)
        ? ReadList(display, rootWindow, info => (NameOf(display, info.name), AreaOf(info)))
        : [];

    private static MonitorArea AreaOf(X11Interop.XRRMonitorInfo info) => new(info.x, info.y, info.width, info.height);

    private static string NameOf(IntPtr display, IntPtr atom)
    {
        var name = X11Interop.XGetAtomName(display, atom);
        if (name == IntPtr.Zero) return "";
        try { return Marshal.PtrToStringUTF8(name) ?? ""; }
        finally { X11Interop.XFree(name); }
    }

    private static T[] ReadList<T>(IntPtr display, IntPtr rootWindow, Func<X11Interop.XRRMonitorInfo, T> read)
    {
        var list = X11Interop.XRRGetMonitors(display, rootWindow, 1, out int count);
        if (list == IntPtr.Zero) return [];
        try
        {
            var monitors = new T[Math.Max(0, count)];
            int size = Marshal.SizeOf<X11Interop.XRRMonitorInfo>();
            for (int i = 0; i < monitors.Length; i++)
                monitors[i] = read(Marshal.PtrToStructure<X11Interop.XRRMonitorInfo>(list + i * size));
            return monitors;
        }
        finally
        {
            X11Interop.XRRFreeMonitors(list);
        }
    }

    private static bool HasMonitorList(IntPtr display)
    {
        try
        {
            return X11Interop.XRRQueryExtension(display, out _, out _) != 0
                && X11Interop.XRRQueryVersion(display, out int major, out int minor) != 0
                && (major, minor).CompareTo((1, 5)) >= 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }
}
