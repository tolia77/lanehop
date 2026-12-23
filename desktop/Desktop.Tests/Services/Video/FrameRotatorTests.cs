using System.Runtime.InteropServices;
using Desktop.Services.Video;
using FluentAssertions;

namespace Desktop.Tests.Services.Video;

public class FrameRotatorTests
{
    // Larger than one block in both directions, and not a multiple of it.
    private const int Width = 70;
    private const int Height = 41;

    private static ScreenFrame Rotate(FrameRotation rotation, int padding)
    {
        var source = StreamPictureTests.Numbered(Width, Height, padding);
        var (w, h) = FrameRotator.SizeAfter(rotation, Width, Height);
        var target = new ScreenFrame(w, h, w * 4);
        var pin = GCHandle.Alloc(source.Pixels, GCHandleType.Pinned);
        try { FrameRotator.Copy(pin.AddrOfPinnedObject(), source.Stride, Width, Height, rotation, target); }
        finally { pin.Free(); }
        return target;
    }

    /// <summary>Follows the top corners: a clockwise quarter turn moves top left to top right.</summary>
    [Theory]
    [InlineData((int)FrameRotation.None, Width, Height, 0, 0, Width - 1, 0)]
    [InlineData((int)FrameRotation.Clockwise90, Height, Width, Height - 1, 0, Height - 1, Width - 1)]
    [InlineData((int)FrameRotation.Clockwise180, Width, Height, Width - 1, Height - 1, 0, Height - 1)]
    [InlineData((int)FrameRotation.Clockwise270, Height, Width, 0, Width - 1, 0, 0)]
    public void Turns_the_picture(
        int rotation, int width, int height, int topLeftX, int topLeftY, int topRightX, int topRightY)
    {
        var frame = Rotate((FrameRotation)rotation, padding: 12);

        (frame.Width, frame.Height).Should().Be((width, height));
        StreamPictureTests.PixelAt(frame.Pixels, frame.Stride, topLeftX, topLeftY).Should().Be(0);
        StreamPictureTests.PixelAt(frame.Pixels, frame.Stride, topRightX, topRightY).Should().Be(Width - 1);
    }

    [Theory]
    [InlineData((int)FrameRotation.None)]
    [InlineData((int)FrameRotation.Clockwise90)]
    [InlineData((int)FrameRotation.Clockwise180)]
    [InlineData((int)FrameRotation.Clockwise270)]
    public void Keeps_every_pixel_exactly_once(int rotation)
    {
        var source = MemoryMarshal.Cast<byte, int>(StreamPictureTests.Numbered(Width, Height).Pixels).ToArray();

        var turned = MemoryMarshal.Cast<byte, int>(Rotate((FrameRotation)rotation, padding: 0).Pixels).ToArray();

        turned.Order().SequenceEqual(source.Order()).Should().BeTrue();
    }

    [Fact]
    public void Refuses_a_target_of_the_wrong_size()
    {
        var act = () => FrameRotator.Copy(
            IntPtr.Zero, 16, 4, 2, FrameRotation.Clockwise90, new ScreenFrame(4, 2, 16));
        act.Should().Throw<ArgumentException>();
    }
}
