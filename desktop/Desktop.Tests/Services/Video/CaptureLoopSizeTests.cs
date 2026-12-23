using System.Collections.Concurrent;
using Desktop.Services;
using Desktop.Services.Interfaces;
using Desktop.Services.Video;
using Desktop.Tests.Services.Display;
using FluentAssertions;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace Desktop.Tests.Services.Video;

/// <summary>
/// The video follows the size of each frame. Uses a real peer connection that is never connected,
/// a scripted screen, and an encoder that only records what it is given.
/// </summary>
public sealed class CaptureLoopSizeTests : IAsyncLifetime
{
    private sealed class ScriptedScreen : IScreenCaptureService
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

        public void Dispose() { }
    }

    private sealed class RecordingEncoder(ConcurrentQueue<Sent> sent, int id) : IVideoEncoder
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

    private sealed record Sent(int Encoder, int Width, int Height, byte Shade, int Bytes);

    private readonly ScriptedScreen _screen = new();
    private readonly ConcurrentQueue<Sent> _sent = new();
    private readonly LogService _log = TestLog.Create();
    private readonly WebRtcService _service;
    private readonly RTCPeerConnection _viewer = new(null);
    private int _answers;
    private int _encoders;

    public CaptureLoopSizeTests()
    {
        _service = new WebRtcService(
            _log,
            message =>
            {
                if (message.Contains("webrtc.answer")) Interlocked.Increment(ref _answers);
                return Task.CompletedTask;
            },
            new ChangingDisplay(),
            _ => new RecordingEncoder(_sent, Interlocked.Increment(ref _encoders)),
            screenCapture: _screen,
            fetchIceServers: () => Task.FromResult(new List<RTCIceServer>()));
    }

    public async Task InitializeAsync()
    {
        await _viewer.createDataChannel("files-ctl");
        _viewer.addTrack(new MediaStreamTrack(new VideoFormat(VideoCodecsEnum.H264, 102), MediaStreamStatusEnum.RecvOnly));
        var offer = _viewer.createOffer();
        await _viewer.setLocalDescription(offer);
        await _service.HandleOfferAsync(offer.sdp);
        _service.SetTargetFps(30);
    }

    public Task DisposeAsync()
    {
        _service.Dispose();
        _viewer.Dispose();
        return Task.CompletedTask;
    }

    private static ScreenFrame Frame(int width, int height, byte shade)
    {
        var frame = new ScreenFrame(width, height, width * 4);
        Array.Fill(frame.Pixels, shade);
        return frame;
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Waited too long: {what}");
            await Task.Delay(5);
        }
    }

    private Task UntilSent(int encoder, int width, int height, byte shade) =>
        Until(() => _sent.Contains(new Sent(encoder, width, height, shade, width * height * 4)),
            $"{width}x{height} from encoder {encoder}");

    private Task UntilPointerUses(int width, int height) =>
        Until(() => _service.LastPictureSize == new PictureSize(width, height), $"pointer size {width}x{height}");

    private async Task UntilCaptured(int more)
    {
        int target = _screen.Captures + more;
        await Until(() => _screen.Captures >= target, $"{more} more captures");
    }

    [Fact]
    public async Task The_video_continues_at_each_new_size_on_the_same_connection()
    {
        _service.LastPictureSize.Should().BeNull();
        _screen.ShowOnce(1920, 1080, 10);
        _service.StartCaptureLoop();
        await UntilSent(1, 1920, 1080, 10);

        _screen.ShowOnce(1280, 720, 20);
        await UntilSent(2, 1280, 720, 20);
        await UntilPointerUses(1280, 720);

        _screen.ShowOnce(720, 1280, 30);
        await UntilSent(3, 606, 1080, 30);

        _screen.ShowOnce(1920, 1080, 40);
        await UntilSent(4, 1920, 1080, 40);
        await UntilPointerUses(1920, 1080);

        _answers.Should().Be(1, "a new size must not need a new connection");
        _sent.GroupBy(s => s.Encoder).Should().OnlyContain(
            g => g.Select(s => s.Width * 10000 + s.Height).Distinct().Count() == 1, "an encoder never changes its size");
    }

    [Fact]
    public async Task An_odd_size_is_sent_even()
    {
        _screen.ShowOnce(1367, 769, 10);
        _service.StartCaptureLoop();

        await UntilSent(1, 1366, 768, 10);
    }

    [Fact]
    public async Task The_encoder_is_kept_while_the_size_is_unchanged()
    {
        byte shade = 0;
        _screen.Answer(() => ScreenCaptureResult.New(Frame(64, 48, shade += 10)));
        _service.StartCaptureLoop();

        await Until(() => _sent.Count >= 20, "20 pictures");

        _encoders.Should().Be(1);
    }

    [Fact]
    public async Task A_quality_change_sends_the_picture_of_a_still_screen_again()
    {
        _screen.ShowOnce(1920, 1080, 10);
        _service.StartCaptureLoop();
        await UntilSent(1, 1920, 1080, 10);

        _service.SetTargetResolution(720);

        await UntilSent(2, 1280, 720, 10);
        await UntilPointerUses(1280, 720);
    }

    [Fact]
    public async Task Lost_captures_are_retried_and_send_nothing()
    {
        _screen.ShowOnce(64, 48, 10);
        _service.StartCaptureLoop();
        await UntilSent(1, 64, 48, 10);

        _screen.Answer(() => ScreenCaptureResult.Lost);
        await UntilCaptured(3); // whatever was in progress is over
        int before = _sent.Count;
        _service.RequestKeyframe();
        await UntilCaptured(20);
        _sent.Count.Should().Be(before, "there is no picture to send, not even on request");

        _screen.ShowOnce(32, 24, 20);
        await UntilSent(2, 32, 24, 20);
    }

    [Fact]
    public async Task A_throwing_capture_is_retried_and_logged_once()
    {
        _screen.Answer(() => throw new InvalidOperationException("driver reset"));
        _service.StartCaptureLoop();
        await UntilCaptured(20);

        _screen.ShowOnce(64, 48, 10);
        await UntilSent(1, 64, 48, 10);

        _log.Snapshot().Count(l => l.Contains("screen capture failed")).Should().Be(1);
    }

    [Fact]
    public async Task A_stopped_loop_is_not_revived_by_a_size_change()
    {
        byte shade = 0;
        bool wide = false;
        _screen.Answer(() => ScreenCaptureResult.New(
            (wide = !wide) ? Frame(64, 48, shade += 10) : Frame(48, 64, shade += 10)));
        _service.StartCaptureLoop();
        await Until(() => _encoders >= 3, "a few restarts");

        // Can land between the loop asking for a restart and the restart itself.
        _service.StopCaptureLoop(wait: true);
        await Task.Delay(200);
        int captures = _screen.Captures;
        await Task.Delay(200);

        _screen.Captures.Should().Be(captures);
    }
}
