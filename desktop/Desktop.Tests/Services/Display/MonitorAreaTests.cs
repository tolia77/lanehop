using Desktop.Services.Display;
using Desktop.Services.Video;
using FluentAssertions;

namespace Desktop.Tests.Services.Display;

public class MonitorAreaTests
{
    private static readonly MonitorArea Whole = new(0, 0, 3840, 1080);
    private static readonly MonitorArea Left = new(0, 0, 1920, 1080);
    private static readonly MonitorArea Right = new(1920, 0, 1920, 1080);

    [Fact]
    public void The_primary_monitor_wins_wherever_it_is() =>
        MonitorArea.Choose([(Left, false), (Right, true)], Whole).Should().Be(Right);

    [Fact]
    public void Without_a_primary_the_first_monitor_is_used() =>
        MonitorArea.Choose([(Right, false), (Left, false)], Whole).Should().Be(Right);

    [Fact]
    public void Without_a_usable_monitor_the_whole_screen_is_used()
    {
        MonitorArea.Choose([], Whole).Should().Be(Whole);
        MonitorArea.Choose([(new MonitorArea(0, 0, 0, 0), true)], Whole).Should().Be(Whole);
    }

    [Theory]
    [InlineData(0, 0, 1920, 0)]
    [InlineData(640, 360, 2880, 540)]
    [InlineData(1280, 720, 3839, 1079)] // the picture's far edge is still on this monitor
    [InlineData(-5, 9999, 1920, 1079)]
    public void A_picture_position_lands_on_the_monitor(int x, int y, int toX, int toY) =>
        Right.FromPicture(x, y, new PictureSize(1280, 720)).Should().Be((toX, toY));

    [Fact]
    public void Without_a_picture_the_position_is_in_monitor_pixels()
    {
        Right.FromPicture(1900, 1000, null).Should().Be((3820, 1000));
        Right.FromPicture(5000, 5000, null).Should().Be((3839, 1079));
    }

    [Fact]
    public void Reopening_is_tried_at_most_four_times_a_second()
    {
        long now = 0;
        var throttle = new RetryThrottle(nowMs: () => now);
        int tries = 0;

        for (; now < 1000; now += 10)
            if (throttle.TryBegin()) tries++;

        tries.Should().Be(4);
    }
}
