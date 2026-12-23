using System;
using Desktop.Services.Video;

namespace Desktop.Services.Display;

/// <summary>
/// Remembers where the viewer's pointer is within the picture. When the monitor changes under a
/// resting pointer, the next click still has to land on the point the viewer sees.
/// </summary>
/// <param name="readMonitor">Current primary monitor, or null when the system does not report one.</param>
internal sealed class PointerPlacement(Func<MonitorArea?> readMonitor)
{
    private (int X, int Y, PictureSize? Picture)? _position;
    private MonitorArea _monitor;

    /// <summary>Desktop position for a move to a position within the picture.</summary>
    /// <exception cref="DisplayUnavailableException">The system reports no monitor.</exception>
    public (int X, int Y) Move(int x, int y, PictureSize? picture)
    {
        _monitor = readMonitor()
            ?? throw new DisplayUnavailableException(UnavailableReason.Error, "The primary monitor is not known.");
        _position = (x, y, picture);
        return _monitor.FromPicture(x, y, picture);
    }

    /// <summary>
    /// Call before pressing a button or scrolling. Returns where to put the pointer first when the
    /// monitor changed since the last move, otherwise null.
    /// </summary>
    public (int X, int Y)? Refresh()
    {
        if (_position is not { } last || readMonitor() is not { } monitor || monitor == _monitor) return null;
        _monitor = monitor;
        return monitor.FromPicture(last.X, last.Y, last.Picture);
    }
}
