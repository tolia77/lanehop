using System;
using System.Collections.Generic;
using Desktop.Services.Video;

namespace Desktop.Platform.Linux.Sharing;

/// <summary>
/// Moves the pointer on a scaled GNOME desktop. GNOME counts absolute positions in pixels of the
/// picture, but the portal in front of it refuses everything beyond the monitor's scaled size, so on a
/// desktop scaled to 200 % they reach only a quarter of it. Relative moves have no such limit. They
/// count in the scaled unit.
/// </summary>
/// <param name="moveTo">Absolute, in pixels of the picture.</param>
/// <param name="moveBy">Relative, in the unit of the scaled desktop.</param>
/// <param name="readClock">Milliseconds; a test seam.</param>
internal sealed class PixelPointer(
    Action<double, double> moveTo, Action<double, double> moveBy, Func<long>? readClock = null)
{
    /// <summary>
    /// How long after an absolute move the place counts as known: somebody may move the mouse on the
    /// device. While a button is held it always counts, because a detour over the reachable part would
    /// disturb the drag.
    /// </summary>
    private const int TrustMs = 1000;

    private readonly Func<long> _readClock = readClock ?? (() => Environment.TickCount64);
    private readonly HashSet<ushort> _heldButtons = [];
    private (double X, double Y)? _last;
    private PictureSize? _lastPicture;
    private long _absoluteMs;

    public void Button(ushort code, bool pressed)
    {
        if (pressed) _heldButtons.Add(code);
        else _heldButtons.Remove(code);
    }

    /// <param name="monitor">Its scaled size; null when it is not known.</param>
    public void Move(double x, double y, PictureSize picture, PictureSize? monitor)
    {
        bool known = picture == _lastPicture && (_heldButtons.Count > 0 || _readClock() - _absoluteMs < TrustMs);
        var last = known ? _last : null;
        _lastPicture = picture;
        _last = null; // unknown when a move fails
        if (monitor == null || (x < monitor.Width && y < monitor.Height))
        {
            MoveTo(x, y);
        }
        else
        {
            if (last is not var (fromX, fromY))
            {
                (fromX, fromY) = (Math.Min(x, monitor.Width - 1), Math.Min(y, monitor.Height - 1));
                MoveTo(fromX, fromY);
            }
            moveBy((x - fromX) * monitor.Width / picture.Width, (y - fromY) * monitor.Height / picture.Height);
        }
        _last = (x, y);
    }

    private void MoveTo(double x, double y)
    {
        moveTo(x, y);
        _absoluteMs = _readClock();
    }
}
