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
    private readonly Func<LogService, IDisplayPower> _openPower;

    /// <remarks>The factories are a test seam; production passes only the session.</remarks>
    public X11DisplayBackendProvider(
        LinuxSessionKind session,
        Func<LogService, IScreenCaptureService>? openScreen = null,
        Func<LogService, IKeyboardService>? openKeyboard = null,
        Func<LogService, IMouseService>? openMouse = null,
        Func<LogService, IDisplayPower>? openPower = null)
    {
        _session = session;
        _openScreen = openScreen ?? OpenScreen;
        _openKeyboard = openKeyboard ?? OpenKeyboard;
        _openMouse = openMouse ?? OpenMouse;
        _openPower = openPower ?? OpenPower;
    }

    public string Name => "x11";

    public CapabilityStatus CheckSession() => _session.X11Status();

    public IDisplayBackend Open(LogService log) => DisplayBackend.Open(
        Name,
        log,
        () => _openScreen(log),
        () => _openKeyboard(log),
        () => _openMouse(log),
        () => _openPower(log));

    private static IScreenCaptureService OpenScreen(LogService log) =>
        OperatingSystem.IsLinux() ? new X11ScreenCaptureService(log) : throw new PlatformNotSupportedException();

    private static IKeyboardService OpenKeyboard(LogService log) =>
        OperatingSystem.IsLinux() ? new LinuxKeyboardService(log) : throw new PlatformNotSupportedException();

    private static IMouseService OpenMouse(LogService log) =>
        OperatingSystem.IsLinux() ? new LinuxMouseService(log) : throw new PlatformNotSupportedException();

    private static IDisplayPower OpenPower(LogService log) =>
        OperatingSystem.IsLinux() ? new X11DisplayPower(log) : throw new PlatformNotSupportedException();
}
