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

    private DisplayBackend(
        string name,
        LogService log,
        IScreenCaptureService? screen,
        DisplayPartStatus screenStatus,
        IKeyboardService keyboard,
        IMouseService mouse,
        DisplayPartStatus inputStatus)
    {
        Name = name;
        _log = log;
        Screen = screen;
        ScreenStatus = screenStatus;
        Keyboard = keyboard;
        Mouse = mouse;
        InputStatus = inputStatus;
    }

    public string Name { get; }
    public DisplayPartStatus ScreenStatus { get; }
    public DisplayPartStatus InputStatus { get; }

    // The status is settled when the backend opens.
    public event Action? StatusChanged { add { } remove { } }

    public IScreenCaptureService? Screen { get; }
    public IKeyboardService Keyboard { get; }
    public IMouseService Mouse { get; }

    /// <summary>Opens every part. Never throws because a part failed to open.</summary>
    public static DisplayBackend Open(
        string name,
        LogService log,
        Func<IScreenCaptureService> openScreen,
        Func<IKeyboardService> openKeyboard,
        Func<IMouseService> openMouse)
    {
        IScreenCaptureService? screen = null;
        var screenStatus = DisplayPartStatus.Available;
        try
        {
            screen = openScreen();
        }
        catch (Exception ex)
        {
            screenStatus = ReportFailure(name, "screen", ex, log);
        }

        IKeyboardService? keyboard = null;
        IMouseService? mouse = null;
        var inputStatus = DisplayPartStatus.Available;
        try
        {
            keyboard = openKeyboard();
            mouse = openMouse();
        }
        catch (Exception ex)
        {
            inputStatus = ReportFailure(name, "input", ex, log);
            DisposePart(keyboard, name, log);
            keyboard = new UnavailableKeyboardService(inputStatus);
            mouse = new UnavailableMouseService(inputStatus);
        }

        return new DisplayBackend(name, log, screen, screenStatus, keyboard, mouse, inputStatus);
    }

    public void Dispose()
    {
        DisposePart(Screen, Name, _log);
        DisposePart(Keyboard, Name, _log);
        DisposePart(Mouse, Name, _log);
    }

    private static DisplayPartStatus ReportFailure(string name, string part, Exception ex, LogService log)
    {
        var status = DisplayPartStatus.Unavailable(
            (ex as DisplayUnavailableException)?.Reason ?? DisplayUnavailableReason.Error);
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
