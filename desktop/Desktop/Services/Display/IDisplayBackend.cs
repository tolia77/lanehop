using System;
using Desktop.Services.Interfaces;

namespace Desktop.Services.Display;

/// <summary>
/// One way of reaching the screen: capture, keyboard and mouse, chosen and opened together because
/// they depend on the same session.
/// </summary>
public interface IDisplayBackend : IDisposable
{
    /// <summary>Short identifier for logs.</summary>
    string Name { get; }

    CapabilityStatus ScreenStatus { get; }

    /// <summary>Status of <see cref="Keyboard"/> and <see cref="Mouse"/> together.</summary>
    CapabilityStatus InputStatus { get; }

    /// <summary>Whether a part can become available later although nothing works at start.</summary>
    bool MayRecover => false;

    /// <summary>Whether <see cref="RequestPermission"/> can end <see cref="UnavailableReason.PermissionRequired"/>.</summary>
    bool CanRequestPermission => false;

    /// <summary>
    /// Asks the person at this device to allow what is missing. Returns at once; the answer arrives as
    /// a change of the statuses. Does nothing while the question is already on the screen.
    /// </summary>
    void RequestPermission()
    {
    }

    /// <summary>
    /// Raised after <see cref="ScreenStatus"/> or <see cref="InputStatus"/> changed, on any thread.
    /// </summary>
    event Action? StatusChanged;

    /// <summary>Null when it could not be opened. Stays the same object while the picture is lost.</summary>
    IScreenCaptureService? Screen { get; }

    /// <summary>Throws <see cref="DisplayUnavailableException"/> on use while input is unavailable.</summary>
    IKeyboardService Keyboard { get; }

    /// <summary>Throws <see cref="DisplayUnavailableException"/> on use while input is unavailable.</summary>
    IMouseService Mouse { get; }
}
