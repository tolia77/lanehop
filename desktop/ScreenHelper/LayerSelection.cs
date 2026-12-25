using HelperProtocol;

namespace ScreenHelper;

internal enum PlaneType { Overlay = 0, Primary = 1, Cursor = 2 }

/// <summary>One monitor output of a graphics card.</summary>
internal sealed record OutputState(uint Id, bool IsActive, int Width, int Height);

/// <summary>One hardware layer that has a buffer.</summary>
/// <param name="Height">Order among the layers, or null when the driver does not say.</param>
internal sealed record PlaneState(
    uint Id, PlaneType Type, uint OutputId, uint BufferId, SourceArea Source, TargetArea Target,
    ushort Alpha, LayerBlend Blend, ulong? Height);

/// <summary>Decides what the picture consists of.</summary>
internal static class LayerSelection
{
    /// <summary>
    /// The first output that shows something, with its layers from the lowest to the highest. Null
    /// when there is none. The cursor alone is no picture.
    /// </summary>
    public static (OutputState Output, IReadOnlyList<PlaneState> Planes)? Choose(
        IReadOnlyList<OutputState> outputs, IReadOnlyList<PlaneState> planes)
    {
        foreach (var output in outputs)
        {
            if (!output.IsActive || output.Width <= 0 || output.Height <= 0) continue;
            var shown = planes
                .Where(p => p.OutputId == output.Id && p.BufferId != 0 && IsVisible(p, output))
                .OrderBy(p => p.Height ?? DefaultHeight(p.Type)).ThenBy(p => DefaultHeight(p.Type)).ThenBy(p => p.Id)
                .ToList();
            if (shown.Any(p => p.Type != PlaneType.Cursor)) return (output, shown);
        }
        return null;
    }

    private static bool IsVisible(PlaneState plane, OutputState output) =>
        plane is { Alpha: > 0, Source: { Width: > 0, Height: > 0 }, Target: { Width: > 0, Height: > 0 } }
        && plane.Target.X < output.Width && (long)plane.Target.X + plane.Target.Width > 0
        && plane.Target.Y < output.Height && (long)plane.Target.Y + plane.Target.Height > 0;

    private static ulong DefaultHeight(PlaneType type) => type switch
    {
        PlaneType.Primary => 0,
        PlaneType.Overlay => 1,
        _ => ulong.MaxValue,
    };
}
