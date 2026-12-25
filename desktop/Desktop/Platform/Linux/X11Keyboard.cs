using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Desktop.Native;

namespace Desktop.Platform.Linux;

/// <summary>One connection to the X server that a Wayland desktop runs for X11 applications.</summary>
internal sealed class X11Keyboard : IX11Keyboard
{
    private readonly IntPtr _display;

    private X11Keyboard(IntPtr display)
    {
        _display = display;
        X11ErrorGuard.Watch(display);
    }

    /// <summary>Null when the session has no X server.</summary>
    public static IX11Keyboard? Connect()
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            var display = X11Interop.XOpenDisplay(null);
            return display == IntPtr.Zero ? null : new X11Keyboard(display);
        }
        catch (DllNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// While a Wayland application is in front, KWin names no window or one of its own, which is not
    /// in the list of applications' windows.
    /// </summary>
    public bool ApplicationIsInFront()
    {
        var active = ReadWindows("_NET_ACTIVE_WINDOW");
        return active.Length > 0 && active[0] != IntPtr.Zero && ReadWindows("_NET_CLIENT_LIST").Contains(active[0]);
    }

    /// <summary>A list of windows from the root window. Empty when it has none.</summary>
    private IntPtr[] ReadWindows(string property)
    {
        const int MaxWindows = 4096;
        var name = X11Interop.XInternAtom(_display, property, onlyIfExists: true);
        if (name == IntPtr.Zero) return [];
        var root = X11Interop.XRootWindow(_display, X11Interop.XDefaultScreen(_display));
        X11Interop.XGetWindowProperty(
            _display, root, name, 0, MaxWindows, false, X11Interop.AnyPropertyType,
            out _, out int format, out var count, out _, out var value);
        try
        {
            ThrowOnError();
            if (format != 32 || count == 0) return [];
            var windows = new IntPtr[(int)count];
            Marshal.Copy(value, windows, 0, windows.Length); // format 32 is returned as C longs
            return windows;
        }
        finally
        {
            if (value != IntPtr.Zero) X11Interop.XFree(value);
        }
    }

    [SupportedOSPlatform("linux")]
    public IReadOnlyList<int> FindEmptyKeys() => LinuxKeyboardService.FindEmptyKeycodes(_display);

    public void Assign(IReadOnlyList<int> keys, IReadOnlyList<uint> keysyms)
    {
        for (int i = 0; i < keys.Count; i++)
            // For both shift levels, as LinuxKeyboardService does.
            X11Interop.XChangeKeyboardMapping(_display, keys[i], 2, [keysyms[i], keysyms[i]], 1);
        X11Interop.XSync(_display, false);
        ThrowOnError();
    }

    private void ThrowOnError()
    {
        if (X11ErrorGuard.TakeError(_display) != 0) throw new IOException("The X server refused a request.");
    }

    public void Dispose()
    {
        X11ErrorGuard.Unwatch(_display);
        X11Interop.XCloseDisplay(_display);
    }
}
