using System;

namespace Desktop.Services.Video;

public enum ScreenPixelFormat
{
    /// <summary>Four bytes per pixel: blue, green, red, unused.</summary>
    Bgra,
}

/// <summary>One picture of the screen. Describes itself, because the next one can have another size.</summary>
public sealed class ScreenFrame
{
    public ScreenFrame(int width, int height, int stride, ScreenPixelFormat format = ScreenPixelFormat.Bgra)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfLessThan(stride, width * 4);
        Width = width;
        Height = height;
        Stride = stride;
        Format = format;
        Pixels = new byte[stride * height];
    }

    public int Width { get; }
    public int Height { get; }

    /// <summary>Bytes from the start of one row to the start of the next.</summary>
    public int Stride { get; }

    public ScreenPixelFormat Format { get; }
    public byte[] Pixels { get; }

    /// <summary>Returns <paramref name="recycled"/> when it has the wanted layout, otherwise a new frame.</summary>
    public static ScreenFrame Reuse(ScreenFrame? recycled, int width, int height, int stride) =>
        recycled is { Format: ScreenPixelFormat.Bgra } frame
        && frame.Width == width && frame.Height == height && frame.Stride == stride
            ? frame
            : new ScreenFrame(width, height, stride);
}

public enum ScreenCaptureOutcome
{
    /// <summary>There is no picture now. Retrying may bring it back.</summary>
    Lost,

    /// <summary>Nothing changed since the last new frame.</summary>
    Unchanged,

    /// <summary>A new frame is attached.</summary>
    New,
}

/// <summary>Answer to one capture attempt. A frame is attached exactly when it is new.</summary>
public readonly record struct ScreenCaptureResult
{
    private ScreenCaptureResult(
        ScreenCaptureOutcome outcome, ScreenFrame? frame, UnavailableReason lossReason = UnavailableReason.None)
    {
        Outcome = outcome;
        Frame = frame;
        LossReason = lossReason;
    }

    public ScreenCaptureOutcome Outcome { get; }
    public ScreenFrame? Frame { get; }

    /// <summary>Why there is no picture. None unless it is lost.</summary>
    public UnavailableReason LossReason { get; }

    public static ScreenCaptureResult Lost => LostBecause(UnavailableReason.NoPicture);
    public static ScreenCaptureResult Unchanged => new(ScreenCaptureOutcome.Unchanged, null);

    public static ScreenCaptureResult LostBecause(UnavailableReason reason) =>
        new(ScreenCaptureOutcome.Lost, null, reason);

    public static ScreenCaptureResult New(ScreenFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return new(ScreenCaptureOutcome.New, frame);
    }
}
