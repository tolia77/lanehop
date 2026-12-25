using System.Runtime.InteropServices;
using Desktop.Platform.Linux.Helper;
using Desktop.Services.Video;
using FluentAssertions;
using HelperProtocol;

namespace Desktop.Tests.Platform.Linux.Helper;

/// <summary>For what draws with a real graphics card. Needs no root and no display server.</summary>
public sealed class RenderNodeFactAttribute : FactAttribute
{
    public RenderNodeFactAttribute() => Skip = TestBuffers.WhyUnusable;
}

/// <summary>Buffers with known content on the first usable graphics card.</summary>
internal static unsafe class TestBuffers
{
    public const uint WithAlpha = 0x34325241, WithoutAlpha = 0x34325258; // AR24, XR24
    private const uint Scanout = 1, Rendering = 4, MapWrite = 2;

    private static readonly nint Device;

    public static uint RenderNode { get; }

    /// <summary>Null when a card can be used.</summary>
    public static string? WhyUnusable { get; }

    static TestBuffers()
    {
        WhyUnusable = "needs a render node in /dev/dri";
        if (!OperatingSystem.IsLinux() || !Directory.Exists("/dev/dri")) return;
        foreach (string path in Directory.GetFiles("/dev/dri", "renderD*").Order())
        {
            try
            {
                uint node = uint.Parse(Path.GetFileName(path)["renderD".Length..]);
                int descriptor = GpuNative.open(path, GpuNative.OpenReadWrite | GpuNative.OpenCloseOnExec);
                if (descriptor < 0) throw new IOException("cannot be opened");
                Device = GpuNative.gbm_create_device(descriptor);
                if (Device == 0) throw new IOException("has no buffers");
                nint buffer = gbm_bo_create(Device, 64, 64, WithAlpha, Scanout | Rendering);
                if (buffer == 0) throw new IOException("cannot create a buffer");
                gbm_bo_destroy(buffer);
                RenderNode = node;
                WhyUnusable = null;
                return;
            }
            catch (Exception ex) when (ex is IOException or DllNotFoundException)
            {
                WhyUnusable = $"needs a usable render node; {path}: {ex.Message}";
            }
        }
    }

    /// <param name="color">0xAARRGGBB for a column and a row counted from the top left.</param>
    public static Layer Layer(
        uint width, uint height, Func<int, int, uint> color, TargetArea target, SourceArea? source = null,
        ushort alpha = ushort.MaxValue, LayerBlend blend = LayerBlend.Premultiplied, uint format = WithAlpha)
    {
        nint buffer = gbm_bo_create(Device, width, height, format, Scanout | Rendering);
        if (buffer == 0) throw new IOException("gbm_bo_create failed");
        try
        {
            var pixels = (byte*)gbm_bo_map(buffer, 0, 0, width, height, MapWrite, out uint stride, out nint map);
            if (pixels == null) throw new IOException("gbm_bo_map failed");
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    *(uint*)(pixels + y * stride + x * 4) = color(x, y);
            gbm_bo_unmap(buffer, map);

            var planes = Enumerable.Range(0, gbm_bo_get_plane_count(buffer)).Select(i => new BufferPlane(
                gbm_bo_get_fd(buffer), gbm_bo_get_offset(buffer, i), gbm_bo_get_stride_for_plane(buffer, i)));
            return new Layer(
                width, height, format, gbm_bo_get_modifier(buffer),
                source ?? new SourceArea(0, 0, width << 16, height << 16), target, alpha, blend, planes.ToArray());
        }
        finally
        {
            gbm_bo_destroy(buffer); // the descriptors keep the memory
        }
    }

    private const string Gbm = "libgbm.so.1";
    [DllImport(Gbm)] private static extern nint gbm_bo_create(nint device, uint width, uint height, uint format, uint usage);
    [DllImport(Gbm)] private static extern void gbm_bo_destroy(nint buffer);
    [DllImport(Gbm)] private static extern void* gbm_bo_map(
        nint buffer, uint x, uint y, uint width, uint height, uint access, out uint stride, out nint map);
    [DllImport(Gbm)] private static extern void gbm_bo_unmap(nint buffer, nint map);
    [DllImport(Gbm)] private static extern int gbm_bo_get_fd(nint buffer);
    [DllImport(Gbm)] private static extern int gbm_bo_get_plane_count(nint buffer);
    [DllImport(Gbm)] private static extern uint gbm_bo_get_offset(nint buffer, int plane);
    [DllImport(Gbm)] private static extern uint gbm_bo_get_stride_for_plane(nint buffer, int plane);
    [DllImport(Gbm)] private static extern ulong gbm_bo_get_modifier(nint buffer);
}

/// <summary>What the drawn frame looks like, pixel by pixel.</summary>
public sealed class GpuLayerDrawerTests
{
    private const int Width = 320, Height = 200;
    private const uint Red = 0xFFFF0000, Green = 0xFF00FF00, Blue = 0xFF0000FF, White = 0xFFFFFFFF, Black = 0xFF000000;

    private static ScreenFrame Draw(params Layer[] layers)
    {
        using var picture = new Picture(Width, Height, TestBuffers.RenderNode, "eDP-1", 1, layers);
        using var drawer = new GpuLayerDrawer(TestBuffers.RenderNode);
        // Captures run on changing threads.
        var first = Task.Run(() => drawer.Draw(picture, null)).Result;
        var frame = Task.Run(() => drawer.Draw(picture, first)).Result;
        frame.Should().BeSameAs(first, "the given frame is used again");
        return frame;
    }

    private static Layer Background(uint color) => TestBuffers.Layer(
        Width, Height, (_, _) => color, new TargetArea(0, 0, Width, Height), format: TestBuffers.WithoutAlpha);

    /// <summary>Compares red, green and blue, one step of rounding aside.</summary>
    private static void ShouldBe(ScreenFrame frame, int x, int y, uint color)
    {
        var pixel = frame.Pixels.AsSpan(y * frame.Stride + x * 4, 3);
        for (int i = 0; i < 3; i++)
            ((int)pixel[i]).Should().BeCloseTo((int)(color >> (i * 8) & 0xFF), 1, "of byte {0} at {1},{2}", i, x, y);
    }

    [RenderNodeFact]
    public void Rows_start_at_the_top_and_colors_with_blue()
    {
        var frame = Draw(TestBuffers.Layer(
            Width, Height, (x, y) => y == 0 ? 0xFF102030 : x == 0 ? Green : Black, new TargetArea(0, 0, Width, Height)));

        (frame.Width, frame.Height).Should().Be((Width, Height));
        frame.Pixels.Take(3).Should().Equal(0x30, 0x20, 0x10);
        ShouldBe(frame, Width - 1, 0, 0xFF102030);
        ShouldBe(frame, 0, 1, Green);
        ShouldBe(frame, 0, Height - 1, Green);
        ShouldBe(frame, 1, 1, Black);
    }

    [RenderNodeFact]
    public void Layers_lie_at_their_exact_place_in_their_order_and_may_reach_over_the_edge()
    {
        uint Halves(int x, int y) => x < 32 ? White : Green;
        var frame = Draw(
            Background(Red),
            TestBuffers.Layer(64, 64, (_, _) => Blue, new TargetArea(100, 50, 64, 64)),
            TestBuffers.Layer(64, 64, (_, _) => White, new TargetArea(150, 50, 64, 64)),
            TestBuffers.Layer(64, 64, Halves, new TargetArea(-32, Height - 10, 64, 64)));

        ShouldBe(frame, 99, 50, Red);
        ShouldBe(frame, 100, 49, Red);
        ShouldBe(frame, 100, 50, Blue);
        ShouldBe(frame, 149, 113, Blue);
        ShouldBe(frame, 150, 113, White);
        ShouldBe(frame, 213, 113, White);
        ShouldBe(frame, 214, 113, Red);
        ShouldBe(frame, 213, 114, Red);
        ShouldBe(frame, 0, Height - 1, Green);
        ShouldBe(frame, 31, Height - 10, Green);
        ShouldBe(frame, 32, Height - 10, Red);
        ShouldBe(frame, 0, Height - 11, Red);
    }

    [RenderNodeFact]
    public void Only_the_source_area_is_shown_at_the_size_of_the_target()
    {
        // Four colors in the middle of a white buffer.
        uint Quarters(int x, int y) => x is < 16 or >= 48 || y is < 16 or >= 48
            ? White
            : (x < 32, y < 32) switch { (true, true) => Red, (false, true) => Green, (true, false) => Blue, _ => Black };
        var middle = new SourceArea(16 << 16, 16 << 16, 32 << 16, 32 << 16);

        var frame = Draw(
            Background(White),
            TestBuffers.Layer(64, 64, Quarters, new TargetArea(10, 10, 32, 32), middle),
            TestBuffers.Layer(64, 64, Quarters, new TargetArea(100, 20, 128, 64), middle));

        // As it is.
        ShouldBe(frame, 9, 10, White);
        ShouldBe(frame, 10, 10, Red);
        ShouldBe(frame, 25, 25, Red);
        ShouldBe(frame, 26, 25, Green);
        ShouldBe(frame, 25, 26, Blue);
        ShouldBe(frame, 41, 41, Black);
        ShouldBe(frame, 42, 41, White);
        // Four times as wide and twice as high. Colors mix next to their borders.
        ShouldBe(frame, 99, 50, White);
        ShouldBe(frame, 130, 35, Red);
        ShouldBe(frame, 200, 35, Green);
        ShouldBe(frame, 130, 70, Blue);
        ShouldBe(frame, 200, 70, Black);
        ShouldBe(frame, 228, 50, White);
    }

    [RenderNodeFact]
    public void Transparency_follows_the_blend_mode_and_the_layer()
    {
        const ushort half = 0x8080; // 128 of 255
        Layer Square(int place, uint color, LayerBlend blend, ushort alpha = ushort.MaxValue) => TestBuffers.Layer(
            64, 64, (_, _) => color, new TargetArea(place * 64, 0, 32, 32),
            new SourceArea(0, 0, 32 << 16, 32 << 16), alpha, blend);

        var frame = Draw(
            Background(Red),
            Square(0, 0x80008000, LayerBlend.Premultiplied),
            Square(1, 0x8000FF00, LayerBlend.Coverage),
            Square(2, 0x8000FF00, LayerBlend.Opaque),
            Square(3, 0x80008000, LayerBlend.Premultiplied, half),
            Square(4, 0x8000FF00, LayerBlend.Opaque, half));

        ShouldBe(frame, 16, 16, 0xFF7F8000);
        ShouldBe(frame, 64 + 16, 16, 0xFF7F8000);
        ShouldBe(frame, 128 + 16, 16, Green);
        ShouldBe(frame, 192 + 16, 16, 0xFFBF4000);
        ShouldBe(frame, 256 + 16, 16, 0xFF7F8000);
        ShouldBe(frame, 16, 40, Red);
    }
}
