using System;
using Desktop.Services.Interfaces;

namespace Desktop.Services.Display;

/// <summary>
/// General <see cref="IDisplayBackend"/> built from a system's own classes. A part that fails to
/// open becomes unavailable without affecting the other part.
/// </summary>
public sealed class DisplayBackend : IDisplayBackend
{
    private readonly LogService _log;
    private readonly WatchedScreen? _screen;
    private readonly CapabilityStatus _openStatus;

    private DisplayBackend(
        string name,
        LogService log,
        WatchedScreen? screen,
        CapabilityStatus openStatus,
        IKeyboardService keyboard,
        IMouseService mouse,
        CapabilityStatus inputStatus)
    {
        Name = name;
        _log = log;
        _screen = screen;
        _openStatus = openStatus;
        Keyboard = keyboard;
        Mouse = mouse;
        InputStatus = inputStatus;
    }

    public string Name { get; }
    public CapabilityStatus ScreenStatus => _screen?.Status ?? _openStatus;
    public CapabilityStatus InputStatus { get; }

    // Only the screen changes after opening.
    public event Action? StatusChanged
    {
        add { if (_screen != null) _screen.StatusChanged += value; }
        remove { if (_screen != null) _screen.StatusChanged -= value; }
    }

    public IScreenCaptureService? Screen => _screen;
    public IKeyboardService Keyboard { get; }
    public IMouseService Mouse { get; }

    /// <summary>Opens every part. Never throws because a part failed to open.</summary>
    /// <param name="openPower">Tells whether the monitor is asleep; without it, it counts as on.</param>
    /// <param name="nowMs">Clock for the time without a picture; a test seam.</param>
    public static DisplayBackend Open(
        string name,
        LogService log,
        Func<IScreenCaptureService> openScreen,
        Func<IKeyboardService> openKeyboard,
        Func<IMouseService> openMouse,
        Func<IDisplayPower>? openPower = null,
        Func<long>? nowMs = null)
    {
        WatchedScreen? screen = null;
        var screenStatus = CapabilityStatus.Available;
        try
        {
            screen = new WatchedScreen(openScreen(), OpenPower(name, openPower, log), log, nowMs);
        }
        catch (Exception ex)
        {
            screenStatus = ReportFailure(name, "screen", ex, log);
        }

        IKeyboardService? keyboard = null;
        IMouseService? mouse = null;
        var inputStatus = CapabilityStatus.Available;
        try
        {
            keyboard = openKeyboard();
            mouse = openMouse();
        }
        catch (Exception ex)
        {
            inputStatus = ReportFailure(name, "input", ex, log);
            DisposePart(keyboard, name, log);
            keyboard = new UnavailableKeyboardService(() => inputStatus);
            mouse = new UnavailableMouseService(() => inputStatus);
        }

        return new DisplayBackend(name, log, screen, screenStatus, keyboard, mouse, inputStatus);
    }

    public void Dispose()
    {
        DisposePart(_screen, Name, _log);
        DisposePart(Keyboard, Name, _log);
        DisposePart(Mouse, Name, _log);
    }

    private static IDisplayPower? OpenPower(string name, Func<IDisplayPower>? open, LogService log)
    {
        try
        {
            return open?.Invoke();
        }
        catch (Exception ex)
        {
            log.Warning($"Display backend {name}: monitor sleep is not noticed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static CapabilityStatus ReportFailure(string name, string part, Exception ex, LogService log)
    {
        var status = CapabilityStatus.Unavailable(
            (ex as DisplayUnavailableException)?.Reason ?? UnavailableReason.Error);
        log.Warning($"Display backend {name}: {part} {status}: {ex.GetType().Name}: {ex.Message}");
        return status;
    }

    private static void DisposePart(object? part, string name, LogService log)
    {
        try
        {
            (part as IDisposable)?.Dispose();
        }
        catch (Exception ex)
        {
            log.Warning($"Display backend {name}: dispose failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
