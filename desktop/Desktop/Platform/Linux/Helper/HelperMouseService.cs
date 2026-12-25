using System;
using System.Threading;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Interfaces;
using Desktop.Services.Video;
using HelperProtocol;

namespace Desktop.Platform.Linux.Helper;

/// <summary>Finds a monitor on the desktop by the name of its connector. Null when it is not there.</summary>
internal delegate MonitorPlace? FindMonitor(string name);

/// <summary>Where a monitor lies, and the box around all monitors, in the same unit.</summary>
internal readonly record struct MonitorPlace(MonitorArea Monitor, MonitorArea Desktop);

/// <summary>
/// The mouse through the root helper's virtual pointer. A position on it covers the box around all
/// monitors, so with several of them the shown one has to be found first.
/// </summary>
internal sealed class HelperMouseService : IMouseService
{
    private readonly HelperInput _input;
    private readonly Func<ShownPicture?> _shown;
    private readonly Func<bool> _isBlank;
    private readonly FindMonitor _findMonitor;
    private readonly PointerPlacement _placement;
    private readonly object _sync = new();
    private MonitorArea _desktop;

    /// <param name="shown">The last picture, or null before the first one.</param>
    /// <param name="isBlank">Whether the screen has no picture now.</param>
    public HelperMouseService(
        HelperInput input, Func<ShownPicture?> shown, Func<bool> isBlank, FindMonitor findMonitor)
    {
        _input = input;
        _shown = shown;
        _isBlank = isBlank;
        _findMonitor = findMonitor;
        _placement = new PointerPlacement(ReadMonitor);
    }

    public void MoveTo(int x, int y, PictureSize? picture)
    {
        if (_shown() is not { } shown)
        {
            _input.Wake();
            throw NoPictureYet();
        }
        InputEvent position;
        try
        {
            lock (_sync)
                position = ToEvent(_placement.Move(x, y, picture ?? new PictureSize(shown.Width, shown.Height)));
        }
        catch (DisplayUnavailableException) when (_isBlank())
        {
            // The viewer cannot see where the pointer goes anyway, and may be trying to wake the screen.
            _input.Wake();
            throw;
        }
        _input.Send(position);
    }

    public void MouseDown(int button)
    {
        FollowMonitor();
        _input.Send(InputEvent.Button(MapButton(button), pressed: true));
    }

    public void MouseUp(int button) => _input.Send(InputEvent.Button(MapButton(button), pressed: false));

    public void Scroll(int clicks)
    {
        if (clicks == 0) return;
        FollowMonitor();
        _input.Send(InputEvent.Wheel(clicks));
    }

    public void Click(int button = 0, int delayMs = 30)
    {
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

    /// <summary>The same as on X11: anything unknown is the left button.</summary>
    private static PointerButton MapButton(int button) => button switch
    {
        1 => PointerButton.Right,
        2 => PointerButton.Middle,
        _ => PointerButton.Left,
    };

    /// <summary>
    /// Puts the pointer back on the point the viewer sees when the shown monitor changed. Refuses the
    /// click when that monitor cannot be found, because it would land somewhere else.
    /// </summary>
    private void FollowMonitor()
    {
        _input.RequireAvailable();
        if (_shown() is null) throw NoPictureYet();
        InputEvent? position;
        lock (_sync)
        {
            if (ReadMonitor() is null)
                throw new DisplayUnavailableException(UnavailableReason.Error, "The shown monitor is not known.");
            position = _placement.Refresh() is { } moved ? ToEvent(moved) : null;
        }
        if (position is { } changed) _input.Send(changed);
    }

    private static DisplayUnavailableException NoPictureYet() =>
        new(UnavailableReason.NoPicture, "There is no picture yet that a position could refer to.");

    /// <summary>With one monitor nothing has to be looked up: it is the whole desktop.</summary>
    private MonitorArea? ReadMonitor()
    {
        if (_shown() is not { } shown) return null;
        var whole = new MonitorArea(0, 0, shown.Width, shown.Height);
        var place = shown.MonitorCount > 1 ? _findMonitor(shown.Monitor) : new MonitorPlace(whole, whole);
        if (place is null) return null;
        _desktop = place.Value.Desktop;
        return place.Value.Monitor;
    }

    private InputEvent ToEvent((int X, int Y) position) => InputEvent.Position(
        Along(position.X - _desktop.X, _desktop.Width), Along(position.Y - _desktop.Y, _desktop.Height));

    /// <summary>The middle of the pixel, so that rounding on the other side cannot miss it.</summary>
    private static ushort Along(int position, int length) =>
        (ushort)Math.Clamp((position * 65536L + 32768) / Math.Max(1, length), 0, ushort.MaxValue);
}
