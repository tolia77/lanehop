using System;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Interfaces;

namespace Desktop.Platform.Windows;

/// <summary>Screen, keyboard and mouse on Windows.</summary>
internal sealed class WindowsDisplayBackendProvider : IDisplayBackendProvider
{
    private readonly Func<LogService, IScreenCaptureService> _openScreen;
    private readonly Func<LogService, IKeyboardService> _openKeyboard;
    private readonly Func<LogService, IMouseService> _openMouse;
    private readonly Func<LogService, IDisplayPower> _openPower;

    /// <remarks>The factories are a test seam; production passes none.</remarks>
    public WindowsDisplayBackendProvider(
        Func<LogService, IScreenCaptureService>? openScreen = null,
        Func<LogService, IKeyboardService>? openKeyboard = null,
        Func<LogService, IMouseService>? openMouse = null,
        Func<LogService, IDisplayPower>? openPower = null)
    {
        _openScreen = openScreen ?? OpenScreen;
        _openKeyboard = openKeyboard ?? OpenKeyboard;
        _openMouse = openMouse ?? OpenMouse;
        _openPower = openPower ?? OpenPower;
    }

    public string Name => "windows";

    public CapabilityStatus CheckSession() => CapabilityStatus.Available;

    public IDisplayBackend Open(LogService log) => DisplayBackend.Open(
        Name,
        log,
        () => _openScreen(log),
        () => _openKeyboard(log),
        () => _openMouse(log),
        () => _openPower(log));

    // Prefer DXGI Desktop Duplication (much faster than GDI on real hardware);
    // fall back to GDI BitBlt if duplication is unavailable (common on VM /
    // headless display adapters).
    private static IScreenCaptureService OpenScreen(LogService log)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();

        try
        {
            return new DxgiScreenCaptureService(log);
        }
        catch (Exception ex)
        {
            log.Info($"DxgiScreenCapture unavailable ({ex.Message}); falling back to GDI capture");
            return new WindowsScreenCaptureService(log);
        }
    }

    private static IKeyboardService OpenKeyboard(LogService log) =>
        OperatingSystem.IsWindows() ? new WindowsKeyboardService(log) : throw new PlatformNotSupportedException();

    private static IMouseService OpenMouse(LogService log) =>
        OperatingSystem.IsWindows() ? new WindowsMouseService(log) : throw new PlatformNotSupportedException();

    private static IDisplayPower OpenPower(LogService log) =>
        OperatingSystem.IsWindows() ? new WindowsDisplayPower(log) : throw new PlatformNotSupportedException();
}
