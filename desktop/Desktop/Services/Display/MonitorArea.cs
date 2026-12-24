using System;
using System.Collections.Generic;
using Desktop.Services.Video;

namespace Desktop.Services.Display;

/// <summary>Where a monitor lies on the desktop, in pixels.</summary>
internal readonly record struct MonitorArea(int X, int Y, int Width, int Height)
{
    /// <summary>
    /// The monitor to show and control: the primary one, else the first one, else the whole screen.
    /// </summary>
    public static MonitorArea Choose(
        IReadOnlyList<(MonitorArea Area, bool Primary)> monitors, MonitorArea wholeScreen) =>
        Choose(monitors) ?? wholeScreen;

    /// <summary>The primary monitor, else the first one, else null.</summary>
    public static MonitorArea? Choose(IReadOnlyList<(MonitorArea Area, bool Primary)> monitors)
    {
        MonitorArea? first = null;
        foreach (var (area, primary) in monitors)
        {
            if (area.Width <= 0 || area.Height <= 0) continue;
            if (primary) return area;
            first ??= area;
        }
        return first;
    }

    /// <summary>
    /// Turns a position within the picture into a desktop position on this monitor. Without a
    /// picture the position is in pixels of the monitor.
    /// </summary>
    public (int X, int Y) FromPicture(int x, int y, PictureSize? picture) =>
        (X + Along(x, picture?.Width, Width), Y + Along(y, picture?.Height, Height));

    private static int Along(int position, int? pictureLength, int length)
    {
        long scaled = pictureLength is { } from && from > 0 ? (long)position * length / from : position;
        return (int)Math.Clamp(scaled, 0, Math.Max(0, length - 1));
    }
}
