using Desktop.Services.Display;
using Desktop.Services.Video;
using FluentAssertions;

namespace Desktop.Tests.Services.Display;

public class PointerPlacementTests
{
    private static readonly MonitorArea Left = new(0, 0, 1920, 1080);
    private static readonly MonitorArea Right = new(1920, 0, 1920, 1080);
    private static readonly PictureSize Picture = new(1280, 720);

    private MonitorArea? _monitor = Left;
    private readonly PointerPlacement _placement;

    public PointerPlacementTests() => _placement = new PointerPlacement(() => _monitor);

    [Fact]
    public void A_resting_pointer_follows_the_primary_monitor_to_one_of_the_same_size()
    {
        _placement.Move(640, 360, Picture).Should().Be((960, 540));

        _monitor = Right;

        _placement.Refresh().Should().Be((2880, 540));
        _placement.Refresh().Should().BeNull("the pointer is there now");
    }

    [Fact]
    public void The_pointer_is_left_alone_while_the_monitor_is_the_same()
    {
        _placement.Move(640, 360, Picture);

        _placement.Refresh().Should().BeNull("somebody at the device may have moved it");
    }

    [Fact]
    public void Nothing_is_moved_before_the_viewer_moved_the_pointer()
    {
        _monitor = Right;

        _placement.Refresh().Should().BeNull();
    }

    [Fact]
    public void An_unknown_monitor_refuses_a_move_but_not_a_click()
    {
        _placement.Move(640, 360, Picture);
        _monitor = null;

        _placement.Refresh().Should().BeNull();
        _placement.Invoking(p => p.Move(1, 1, Picture)).Should().Throw<DisplayUnavailableException>();
    }
}
