using Desktop.Services.Video;
using FluentAssertions;

namespace Desktop.Tests.Services.Video;

public class StreamPictureTests
{
    [Theory]
    [InlineData(1920, 1080, 1080, 1920, 1080)]
    [InlineData(1280, 720, 1080, 1280, 720)] // never enlarged
    [InlineData(1920, 1080, 720, 1280, 720)]
    [InlineData(1920, 1080, 480, 852, 480)]
    [InlineData(1080, 1920, 1080, 606, 1080)] // portrait
    [InlineData(1367, 769, 1080, 1366, 768)]
    [InlineData(1, 1, 1080, 2, 2)]
    public void Size_is_even_and_no_higher_than_the_quality_setting(int w, int h, int max, int toW, int toH) =>
        StreamPicture.SizeFor(w, h, max).Should().Be(new PictureSize(toW, toH));

    /// <summary>Frame whose pixels hold their own position; padding bytes are 0xEE.</summary>
    internal static ScreenFrame Numbered(int width, int height, int padding = 0)
    {
        var frame = new ScreenFrame(width, height, width * 4 + padding);
        Array.Fill(frame.Pixels, (byte)0xEE);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
            BitConverter.TryWriteBytes(frame.Pixels.AsSpan(y * frame.Stride + x * 4), y * 1000 + x);
        return frame;
    }

    internal static int PixelAt(byte[] pixels, int stride, int x, int y) =>
        BitConverter.ToInt32(pixels, y * stride + x * 4);

    [Fact]
    public void A_fitting_frame_is_passed_on_without_a_copy()
    {
        var frame = Numbered(4, 2);
        byte[]? buffer = null;

        StreamPicture.Prepare(frame, new PictureSize(4, 2), ref buffer).Should().BeSameAs(frame.Pixels);
        buffer.Should().BeNull();
    }

    [Theory]
    [InlineData(5, 3, 0)] // odd size
    [InlineData(4, 2, 8)] // padded rows
    public void An_odd_or_padded_frame_is_cropped_not_blurred(int width, int height, int padding)
    {
        byte[]? buffer = null;
        var picture = StreamPicture.Prepare(Numbered(width, height, padding), new PictureSize(4, 2), ref buffer);

        picture.Length.Should().Be(4 * 2 * 4);
        for (int y = 0; y < 2; y++)
        for (int x = 0; x < 4; x++)
            PixelAt(picture, 16, x, y).Should().Be(y * 1000 + x);
    }

    [Fact]
    public void The_buffer_is_reused_until_the_size_changes()
    {
        byte[]? buffer = null;
        var first = StreamPicture.Prepare(new ScreenFrame(16, 16, 64), new PictureSize(8, 8), ref buffer);

        StreamPicture.Prepare(new ScreenFrame(16, 16, 64), new PictureSize(8, 8), ref buffer).Should().BeSameAs(first);
        StreamPicture.Prepare(new ScreenFrame(16, 16, 64), new PictureSize(4, 4), ref buffer).Length.Should().Be(64);
    }

    [Fact]
    public void A_frame_is_recycled_only_with_the_same_layout()
    {
        var frame = new ScreenFrame(4, 2, 16);

        ScreenFrame.Reuse(frame, 4, 2, 16).Should().BeSameAs(frame);
        ScreenFrame.Reuse(frame, 2, 4, 16).Should().NotBeSameAs(frame);
        ScreenFrame.Reuse(frame, 4, 2, 24).Stride.Should().Be(24);
        ScreenFrame.Reuse(null, 4, 2, 16).Pixels.Length.Should().Be(32);
    }
}
