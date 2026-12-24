using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Interfaces;
using Desktop.Services.Video;

namespace Desktop.Platform.Windows;

/// <summary>
/// Windows mouse input simulation via Win32 SetCursorPos and mouse_event.
/// Ported from WPF MouseService. Uses absolute positioning (primary monitor).
/// Button mapping: 0=left, 1=right, 2=middle (matches frontend mapButtonToBackend).
/// </summary>
[SupportedOSPlatform("windows")]
internal class WindowsMouseService : IMouseService
{
    private readonly LogService _log;
    private readonly PointerPlacement _placement;
    private readonly SetCursor _setCursor;
    private readonly SendMouseEvent _sendEvent;

    internal delegate bool SetCursor(int x, int y);
    internal delegate void SendMouseEvent(uint flags, uint dx, uint dy, int data, UIntPtr extraInfo);

    // mouse_event flag constants
    internal const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;

    /// <remarks>The calls into Windows are a test seam; production passes only the log.</remarks>
    public WindowsMouseService(
        LogService log,
        Func<MonitorArea?>? readMonitor = null,
        SetCursor? setCursor = null,
        SendMouseEvent? sendEvent = null)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _placement = new PointerPlacement(readMonitor ?? (() => WindowsPrimaryMonitor.Read()?.Area));
        _setCursor = setCursor ?? SetCursorPos;
        _sendEvent = sendEvent ?? mouse_event;
    }

    public void MoveTo(int x, int y, PictureSize? picture)
    {
        try
        {
            Place(_placement.Move(x, y, picture));
        }
        finally
        {
            // SetCursorPos is not user input for Windows. This move by nothing is, so it wakes a
            // sleeping monitor and keeps it awake, as a real mouse does. Sent for a refused move
            // too: Windows may report no monitor just because it sleeps.
            _sendEvent(MOUSEEVENTF_MOVE, 0, 0, 0, UIntPtr.Zero);
        }
    }

    private void Place((int X, int Y) position)
    {
        if (!_setCursor(position.X, position.Y))
        {
            int err = Marshal.GetLastWin32Error();
            _log.Warning($"WindowsMouseService: SetCursorPos failed. Win32Error={err}, x={position.X}, y={position.Y}");
        }
    }

    private void FollowMonitor()
    {
        if (_placement.Refresh() is { } moved) Place(moved);
    }

    public void MouseDown(int button)
    {
        FollowMonitor();
        var flag = MapButtonToDownFlag(button);
        _sendEvent(flag, 0, 0, 0, UIntPtr.Zero);
    }

    public void MouseUp(int button)
    {
        var flag = MapButtonToUpFlag(button);
        _sendEvent(flag, 0, 0, 0, UIntPtr.Zero);
    }

    public void Scroll(int clicks)
    {
        FollowMonitor();
        _sendEvent(MOUSEEVENTF_WHEEL, 0, 0, clicks * 120, UIntPtr.Zero);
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

    private uint MapButtonToDownFlag(int button) => button switch
    {
        0 => MOUSEEVENTF_LEFTDOWN,
        1 => MOUSEEVENTF_RIGHTDOWN,
        2 => MOUSEEVENTF_MIDDLEDOWN,
        _ => MOUSEEVENTF_LEFTDOWN,
    };

    private uint MapButtonToUpFlag(int button) => button switch
    {
        0 => MOUSEEVENTF_LEFTUP,
        1 => MOUSEEVENTF_RIGHTUP,
        2 => MOUSEEVENTF_MIDDLEUP,
        _ => MOUSEEVENTF_LEFTUP,
    };

    // Win32 PInvoke declarations

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetCursorPos(int X, int Y);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint dwFlags, uint dx, uint dy, int dwData, UIntPtr dwExtraInfo);
}
