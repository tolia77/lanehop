using System;

namespace Desktop.Services.Video;

/// <summary>Turns a screen frame into the picture that is encoded.</summary>
internal static class StreamPicture
{
    /// <summary>
    /// Size to send for a screen of the given size: never enlarged, no higher than
    /// <paramref name="maxHeight"/>, and even, because the video format stores color for 2x2 pixels.
    /// </summary>
    public static PictureSize SizeFor(int width, int height, int maxHeight)
    {
        if (maxHeight < height)
        {
            width = (int)(width * ((float)maxHeight / height));
            height = maxHeight;
        }
        return new PictureSize(Math.Max(2, width & ~1), Math.Max(2, height & ~1));
    }

    /// <summary>
    /// Returns tightly packed pixels of the given size: the frame's own when they already fit,
    /// otherwise <paramref name="buffer"/>, which is replaced when its length is wrong.
    /// </summary>
    public static byte[] Prepare(ScreenFrame frame, PictureSize size, ref byte[]? buffer)
    {
        int rowBytes = size.Width * 4;
        if (frame.Width == size.Width && frame.Height == size.Height && frame.Stride == rowBytes)
            return frame.Pixels;

        if (buffer?.Length != rowBytes * size.Height) buffer = new byte[rowBytes * size.Height];

        // An odd size only loses its last column or row: scaling by one pixel would blur the text.
        if (frame.Width - size.Width is 0 or 1 && frame.Height - size.Height is 0 or 1)
        {
            for (int y = 0; y < size.Height; y++)
                Buffer.BlockCopy(frame.Pixels, y * frame.Stride, buffer, y * rowBytes, rowBytes);
        }
        else
        {
            FrameScaler.Scale(frame.Pixels, frame.Width, frame.Height, frame.Stride, buffer, size.Width, size.Height);
        }
        return buffer;
    }
}
