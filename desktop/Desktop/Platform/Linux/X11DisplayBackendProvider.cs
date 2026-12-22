using System;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Interfaces;

namespace Desktop.Platform.Linux;

/// <summary>Screen, keyboard and mouse through X11, for X11 sessions only.</summary>
internal sealed class X11DisplayBackendProvider : IDisplayBackendProvider
{
    private readonly LinuxSessionKind _session;
    private readonly Func<LogService, IScreenCaptureService> _openScreen;
    private readonly Func<LogService, IKeyboardService> _openKeyboard;
    private readonly Func<LogService, IMouseService> _openMouse;

    /// <remarks>The factories are a test seam; production passes only the session.</remarks>
    public X11DisplayBackendProvider(
        LinuxSessionKind session,
        Func<LogService, IScreenCaptureService>? openScreen = null,
        Func<LogService, IKeyboardService>? openKeyboard = null,
        Func<LogService, IMouseService>? openMouse = null)
    {
        _session = session;
        _openScreen = openScreen ?? OpenScreen;
        _openKeyboard = openKeyboard ?? OpenKeyboard;
        _openMouse = openMouse ?? OpenMouse;
    }

    public string Name => "x11";

    public DisplayPartStatus CheckSession() => _session switch
    {
        LinuxSessionKind.X11 => DisplayPartStatus.Available,
        LinuxSessionKind.NoDisplay => DisplayPartStatus.Unavailable(DisplayUnavailableReason.NoDisplay),
        _ => DisplayPartStatus.Unavailable(DisplayUnavailableReason.UnsupportedSession),
    };

    public IDisplayBackend Open(LogService log) => DisplayBackend.Open(
        Name,
        log,
        () => _openScreen(log),
        () => RequireInputExtension(_openKeyboard(log)),
        () => _openMouse(log));

    // Keyboard and mouse both go through XTEST, and without it X11 drops their events silently.
    private static IKeyboardService RequireInputExtension(IKeyboardService keyboard)
    {
        if (keyboard.IsXtestAvailable) return keyboard;

        (keyboard as IDisposable)?.Dispose();
        throw new DisplayUnavailableException(
            DisplayUnavailableReason.Error, "The X server has no XTEST extension.");
    }

    private static IScreenCaptureService OpenScreen(LogService log) =>
        OperatingSystem.IsLinux() ? new X11ScreenCaptureService(log) : throw new PlatformNotSupportedException();

    private static IKeyboardService OpenKeyboard(LogService log) =>
        OperatingSystem.IsLinux() ? new LinuxKeyboardService(log) : throw new PlatformNotSupportedException();

    private static IMouseService OpenMouse(LogService log) =>
        OperatingSystem.IsLinux() ? new LinuxMouseService(log) : throw new PlatformNotSupportedException();
}
