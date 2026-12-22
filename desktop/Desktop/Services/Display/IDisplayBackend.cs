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

    DisplayPartStatus ScreenStatus { get; }

    /// <summary>Status of <see cref="Keyboard"/> and <see cref="Mouse"/> together.</summary>
    DisplayPartStatus InputStatus { get; }

    /// <summary>
    /// Raised after <see cref="ScreenStatus"/> or <see cref="InputStatus"/> changed, on any thread.
    /// </summary>
    event Action? StatusChanged;

    /// <summary>Null unless <see cref="ScreenStatus"/> is available.</summary>
    IScreenCaptureService? Screen { get; }

    /// <summary>Throws <see cref="DisplayUnavailableException"/> on use while input is unavailable.</summary>
    IKeyboardService Keyboard { get; }

    /// <summary>Throws <see cref="DisplayUnavailableException"/> on use while input is unavailable.</summary>
    IMouseService Mouse { get; }
}
