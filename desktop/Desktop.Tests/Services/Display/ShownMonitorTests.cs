using Desktop.Services.Display;
using FluentAssertions;

namespace Desktop.Tests.Services.Display;

public class ShownMonitorTests
{
    private static readonly MonitorArea Whole = new(0, 0, 320, 200);
    private static readonly MonitorArea Monitor = new(0, 0, 1920, 1080);

    [Fact]
    public void A_system_that_never_lists_a_monitor_is_shown_whole()
    {
        var shown = new ShownMonitor();

        shown.Choose([], Whole).Should().Be(Whole);
        shown.Choose([], Whole).Should().Be(Whole);
    }

    [Fact]
    public void A_removed_monitor_leaves_nothing_until_it_returns()
    {
        var shown = new ShownMonitor();
        shown.Choose([(Monitor, true)], Whole).Should().Be(Monitor);

        shown.Choose([], Whole).Should().BeNull();
        shown.Choose([], Whole).Should().BeNull();

        shown.Choose([(Monitor, false)], Whole).Should().Be(Monitor);
    }
}
