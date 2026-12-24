using System.Collections.Generic;

namespace Desktop.Services.Display;

/// <summary>
/// Chooses the monitor to show, and remembers whether the system ever listed one: a system that
/// never does is shown whole, but a monitor that went away leaves nothing to show.
/// </summary>
internal sealed class ShownMonitor
{
    private bool _listed;

    /// <summary>Null when a monitor was listed before and none is now.</summary>
    public MonitorArea? Choose(
        IReadOnlyList<(MonitorArea Area, bool Primary)> monitors, MonitorArea wholeScreen)
    {
        if (MonitorArea.Choose(monitors) is { } monitor)
        {
            _listed = true;
            return monitor;
        }
        return _listed ? null : wholeScreen;
    }
}
