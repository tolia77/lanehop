using System;
using System.Runtime.Versioning;
using System.Threading;
using Desktop.Native;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Interfaces;
using Desktop.Services.Video;

namespace Desktop.Platform.Linux;

/// <summary>
/// Linux mouse input simulation via X11 XTEST extension.
/// Opens its own X11 display connection (X11 is not thread-safe).
/// Button mapping: frontend 0=left, 1=right, 2=middle -> X11 1=left, 2=middle, 3=right.
/// Scroll uses button 4 (up) and button 5 (down) with press+release pairs.
/// </summary>
[SupportedOSPlatform("linux")]
internal class LinuxMouseService : IMouseService, IDisposable
{
    private readonly LogService _log;
    private readonly IntPtr _display;
    private readonly int _screen;
    private readonly PointerPlacement _placement;
    private readonly bool _hasDpms;

    public LinuxMouseService(LogService log)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));

        _display = X11Interop.XOpenDisplay(null);
        if (_display == IntPtr.Zero)
            throw new DisplayUnavailableException(
                UnavailableReason.NoDisplay,
                "Failed to open X11 display for mouse service. Ensure DISPLAY is set.");

        X11ErrorGuard.Watch(_display);
        _screen = X11Interop.XDefaultScreen(_display);
        var primaryMonitor = new X11PrimaryMonitor(log, _display, X11Interop.XRootWindow(_display, _screen));
        _placement = new PointerPlacement(primaryMonitor.ReadForPointer);
        _hasDpms = X11Interop.DPMSQueryExtension(_display, out _, out _) != 0
            && X11Interop.DPMSCapable(_display) != 0;
    }

    /// <summary>
    /// Maps frontend button codes to X11 button numbers.
    /// Frontend: 0=left, 1=right, 2=middle
    /// X11:      1=left, 2=middle, 3=right
    /// </summary>
    private static uint MapButton(int frontendButton) => frontendButton switch
    {
        0 => 1,  // left -> X11 button 1
        1 => 3,  // right -> X11 button 3 (frontend swaps: 1=right)
        2 => 2,  // middle -> X11 button 2
        _ => 1   // default left
    };

    public void MoveTo(int x, int y, PictureSize? picture)
    {
        Place(_placement.Move(x, y, picture));
        WakeMonitor();
        X11Interop.XFlush(_display);
    }

    /// <summary>
    /// A real mouse wakes a monitor that the X server put to sleep; simulated moves do not always.
    /// </summary>
    private void WakeMonitor()
    {
        if (_hasDpms
            && X11Interop.DPMSInfo(_display, out ushort level, out _) != 0
            && level != X11Interop.DPMSModeOn)
            X11Interop.DPMSForceLevel(_display, X11Interop.DPMSModeOn);
    }

    private void Place((int X, int Y) position) =>
        X11Interop.XTestFakeMotionEvent(_display, _screen, position.X, position.Y, 0);

    private void FollowMonitor()
    {
        if (_placement.Refresh() is { } moved) Place(moved);
    }

    public void MouseDown(int button)
    {
        FollowMonitor();
        var x11Button = MapButton(button);
        X11Interop.XTestFakeButtonEvent(_display, x11Button, true, 0);
        X11Interop.XFlush(_display);
    }

    public void MouseUp(int button)
    {
        var x11Button = MapButton(button);
        X11Interop.XTestFakeButtonEvent(_display, x11Button, false, 0);
        X11Interop.XFlush(_display);
    }

    public void Scroll(int clicks)
    {
        if (clicks == 0) return;
        FollowMonitor();

        // X11 scroll: button 4 = scroll up, button 5 = scroll down
        // Each scroll unit requires a press+release pair
        uint scrollButton = clicks > 0 ? 4u : 5u;
        int count = Math.Abs(clicks);

        for (int i = 0; i < count; i++)
        {
            X11Interop.XTestFakeButtonEvent(_display, scrollButton, true, 0);
            X11Interop.XTestFakeButtonEvent(_display, scrollButton, false, 0);
        }

        X11Interop.XFlush(_display);
    }

    public void Click(int button = 0, int delayMs = 30)
    {
        if (delayMs < 0) delayMs = 0;
        MouseDown(button);
        if (delayMs > 0) Thread.Sleep(delayMs);
        MouseUp(button);
    }

    public void DoubleClick(int delayMs = 120)
    {
        if (delayMs < 0) delayMs = 0;
        Click(0, delayMs / 2);
        if (delayMs > 0) Thread.Sleep(delayMs / 2);
        Click(0, delayMs / 2);
    }

    public void Dispose()
    {
        if (_display != IntPtr.Zero)
        {
            X11ErrorGuard.Unwatch(_display);
            X11Interop.XCloseDisplay(_display);
        }
    }
}
