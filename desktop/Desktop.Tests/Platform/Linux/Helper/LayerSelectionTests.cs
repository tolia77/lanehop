using FluentAssertions;
using HelperProtocol;
using ScreenHelper;

namespace Desktop.Tests.Platform.Linux.Helper;

/// <summary>Which hardware layers make up the picture, and in which order.</summary>
public class LayerSelectionTests
{
    private static readonly OutputState Monitor = new(1, true, 1920, 1080);

    private static PlaneState Plane(
        uint id, PlaneType type = PlaneType.Primary, uint output = 1, ulong? height = null,
        TargetArea? target = null, ushort alpha = 65535) => new(
        id, type, output, BufferId: id + 100, new SourceArea(0, 0, 64 << 16, 64 << 16),
        target ?? new TargetArea(0, 0, 1920, 1080), alpha, LayerBlend.Premultiplied, height);

    private static uint[]? Order(params PlaneState[] planes) =>
        LayerSelection.Choose([Monitor], planes)?.Planes.Select(p => p.Id).ToArray();

    [Fact]
    public void Layers_follow_the_order_the_driver_gives() =>
        Order(Plane(1, height: 2), Plane(2, PlaneType.Cursor, height: 255), Plane(3, PlaneType.Overlay, height: 0))
            .Should().Equal(3, 1, 2);

    [Fact]
    public void Without_an_order_the_cursor_is_on_top_of_overlays_and_the_primary_layer() =>
        Order(Plane(1, PlaneType.Cursor), Plane(2, PlaneType.Overlay), Plane(3)).Should().Equal(3, 2, 1);

    [Fact]
    public void Layers_that_cannot_be_seen_are_left_out() =>
        Order(
            Plane(1),
            Plane(2, PlaneType.Overlay, alpha: 0),
            Plane(3, PlaneType.Cursor, target: new TargetArea(-64, 0, 64, 64)),
            Plane(4, PlaneType.Cursor, target: new TargetArea(1919, 1079, 64, 64)),
            Plane(5, PlaneType.Overlay, target: new TargetArea(0, 1080, 64, 64)))
            .Should().Equal(1, 4);

    [Fact]
    public void The_cursor_alone_is_no_picture() => Order(Plane(1, PlaneType.Cursor)).Should().BeNull();

    [Fact]
    public void The_first_monitor_that_shows_something_is_taken()
    {
        OutputState[] outputs = [new(1, false, 1920, 1080), new(2, true, 0, 0), new(3, true, 800, 600), new(4, true, 1024, 768), Monitor with { Id = 5 }];

        var chosen = LayerSelection.Choose(outputs, [Plane(10, output: 1), Plane(11, output: 2), Plane(14, output: 4), Plane(15, output: 5)]);

        chosen!.Value.Output.Id.Should().Be(4, "the third one is on but has no layers");
        chosen.Value.Planes.Select(p => p.Id).Should().Equal(14);
    }

    [Fact]
    public void A_blanked_monitor_shows_nothing() =>
        LayerSelection.Choose([Monitor with { IsActive = false }], [Plane(1)]).Should().BeNull();
}
