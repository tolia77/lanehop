using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Desktop.Services.Display;

namespace Desktop.Platform.Windows;

/// <summary>
/// Finds the current primary monitor. Both captures and the pointer use it, so a click always
/// lands on the monitor that is shown.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsPrimaryMonitor
{
    /// <summary>Null while Windows has no monitor, for example in the middle of a change.</summary>
    public static (IntPtr Handle, MonitorArea Area)? Read()
    {
        // The primary monitor always contains the desktop's origin.
        var handle = MonitorFromPoint(default, MONITOR_DEFAULTTOPRIMARY);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (handle == IntPtr.Zero || !GetMonitorInfoW(handle, ref info)) return null;

        var rect = info.rcMonitor;
        var area = new MonitorArea(rect.left, rect.top, rect.right - rect.left, rect.bottom - rect.top);
        return area is { Width: > 0, Height: > 0 } ? (handle, area) : null;
    }

    private const uint MONITOR_DEFAULTTOPRIMARY = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int left;
        public int top;
        public int right;
        public int bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);
}
