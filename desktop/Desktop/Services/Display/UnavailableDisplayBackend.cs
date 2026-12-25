using System;
using Desktop.Services.Interfaces;

namespace Desktop.Services.Display;

/// <summary>Stands in when no display backend works: no screen, and input that refuses every call.</summary>
public sealed class UnavailableDisplayBackend : IDisplayBackend
{
    public UnavailableDisplayBackend(UnavailableReason reason) : this(reason, reason)
    {
    }

    public UnavailableDisplayBackend(UnavailableReason screen, UnavailableReason input)
    {
        ScreenStatus = CapabilityStatus.Unavailable(screen);
        InputStatus = CapabilityStatus.Unavailable(input);
        Keyboard = new UnavailableKeyboardService(() => InputStatus);
        Mouse = new UnavailableMouseService(() => InputStatus);
    }

    public string Name => "unavailable";
    public CapabilityStatus ScreenStatus { get; }
    public CapabilityStatus InputStatus { get; }

    // The status is settled when the backend opens.
    public event Action? StatusChanged { add { } remove { } }

    public IScreenCaptureService? Screen => null;
    public IKeyboardService Keyboard { get; }
    public IMouseService Mouse { get; }

    public void Dispose()
    {
    }
}
