using System;
using Desktop.Services.Interfaces;

namespace Desktop.Services.Display;

/// <summary>Stands in when no display backend works: no screen, and input that refuses every call.</summary>
public sealed class UnavailableDisplayBackend : IDisplayBackend
{
    public UnavailableDisplayBackend(DisplayUnavailableReason reason)
    {
        var status = DisplayPartStatus.Unavailable(reason);
        ScreenStatus = status;
        InputStatus = status;
        Keyboard = new UnavailableKeyboardService(status);
        Mouse = new UnavailableMouseService(status);
    }

    public string Name => "unavailable";
    public DisplayPartStatus ScreenStatus { get; }
    public DisplayPartStatus InputStatus { get; }

    // The status is settled when the backend opens.
    public event Action? StatusChanged { add { } remove { } }

    public IScreenCaptureService? Screen => null;
    public IKeyboardService Keyboard { get; }
    public IMouseService Mouse { get; }

    public void Dispose()
    {
    }
}
