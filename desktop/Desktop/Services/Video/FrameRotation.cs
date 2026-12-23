using System;

namespace Desktop.Services.Video;

/// <summary>Clockwise turn that makes a picture upright.</summary>
internal enum FrameRotation
{
    None,
    Clockwise90,
    Clockwise180,
    Clockwise270,
}

internal static class FrameRotator
{
    // Neighbouring source rows end up in neighbouring columns; small blocks keep both in the cache.
    private const int BlockSize = 32;

    public static (int Width, int Height) SizeAfter(FrameRotation rotation, int width, int height) =>
        rotation is FrameRotation.Clockwise90 or FrameRotation.Clockwise270 ? (height, width) : (width, height);

    /// <summary>Copies a four-byte-per-pixel picture into <paramref name="target"/>, turning it upright.</summary>
    /// <param name="target">Must have the size given by <see cref="SizeAfter"/>.</param>
    public static unsafe void Copy(
        IntPtr source, int sourceStride, int width, int height, FrameRotation rotation, ScreenFrame target)
    {
        if ((target.Width, target.Height) != SizeAfter(rotation, width, height))
            throw new ArgumentException("The target frame does not have the rotated size.", nameof(target));

        fixed (byte* pixels = target.Pixels)
        {
            if (rotation == FrameRotation.None)
            {
                for (int y = 0; y < height; y++)
                {
                    Buffer.MemoryCopy(
                        (byte*)source + (long)y * sourceStride, pixels + (long)y * target.Stride, width * 4L, width * 4L);
                }
                return;
            }

            // Where the first source pixel lands, and how far one step right or down moves from it.
            long stride = target.Stride;
            var (start, right, down) = rotation switch
            {
                FrameRotation.Clockwise90 => ((height - 1) * 4L, stride, -4L),
                FrameRotation.Clockwise180 => ((height - 1) * stride + (width - 1) * 4L, -4L, -stride),
                _ => ((width - 1) * stride, -stride, 4L),
            };

            for (int blockY = 0; blockY < height; blockY += BlockSize)
            for (int blockX = 0; blockX < width; blockX += BlockSize)
            {
                int endY = Math.Min(blockY + BlockSize, height);
                int endX = Math.Min(blockX + BlockSize, width);
                for (int y = blockY; y < endY; y++)
                {
                    var row = (uint*)((byte*)source + (long)y * sourceStride);
                    byte* to = pixels + start + y * down + blockX * right;
                    for (int x = blockX; x < endX; x++, to += right) *(uint*)to = row[x];
                }
            }
        }
    }
}
