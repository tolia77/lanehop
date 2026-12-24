using System.Collections.Concurrent;
using Desktop.Services.Interfaces;
using Desktop.Services.Video;
using SIPSorceryMedia.Abstractions;

namespace Desktop.Tests.Services.Video;

/// <summary>Screen whose answers the test sets while it is in use.</summary>
internal sealed class ScriptedScreen : IScreenCaptureService
{
    private readonly object _sync = new();
    private Func<ScreenCaptureResult> _next = () => ScreenCaptureResult.Lost;
    private int _captures;

    public int Captures => Volatile.Read(ref _captures);

    public void Answer(Func<ScreenCaptureResult> next)
    {
        lock (_sync) _next = next;
    }

    /// <summary>One new frame filled with <paramref name="shade"/>, then a still screen.</summary>
    public void ShowOnce(int width, int height, byte shade)
    {
        bool shown = false;
        Answer(() =>
        {
            if (shown) return ScreenCaptureResult.Unchanged;
            shown = true;
            return ScreenCaptureResult.New(Frame(width, height, shade));
        });
    }

    public ScreenCaptureResult Capture(ScreenFrame? recycled)
    {
        lock (_sync)
        {
            Interlocked.Increment(ref _captures);
            return _next();
        }
    }

    public static ScreenFrame Frame(int width, int height, byte shade)
    {
        var frame = new ScreenFrame(width, height, width * 4);
        Array.Fill(frame.Pixels, shade);
        return frame;
    }

    public void Dispose() { }
}

/// <summary>Encoder that only records what it is given.</summary>
internal sealed class RecordingEncoder(ConcurrentQueue<Sent> sent, int id) : IVideoEncoder
{
    public List<VideoFormat> SupportedFormats { get; } = [new(VideoCodecsEnum.H264, 102)];

    public byte[] EncodeVideo(int width, int height, byte[] sample, VideoPixelFormatsEnum pixelFormat, VideoCodecsEnum codec)
    {
        sent.Enqueue(new Sent(id, width, height, sample[0], sample.Length));
        return [0, 0, 0, 1, 0x65, 1];
    }

    public byte[] EncodeVideoFaster(RawImage rawImage, VideoCodecsEnum codec) => throw new NotSupportedException();
    public void ForceKeyFrame() { }
    public IEnumerable<VideoSample> DecodeVideo(byte[] encodedSample, VideoPixelFormatsEnum pixelFormat, VideoCodecsEnum codec) =>
        throw new NotSupportedException();
    public IEnumerable<RawImage> DecodeVideoFaster(byte[] encodedSample, VideoPixelFormatsEnum pixelFormat, VideoCodecsEnum codec) =>
        throw new NotSupportedException();
    public void Dispose() { }
}

internal sealed record Sent(int Encoder, int Width, int Height, byte Shade, int Bytes);
