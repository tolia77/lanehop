using System.Collections.Concurrent;
using System.Text.Json;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Video;
using Desktop.Tests.Commands.Fakes;
using Desktop.Tests.Services.Display;
using FluentAssertions;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace Desktop.Tests.Services.Video;

/// <summary>
/// The picture goes away and returns while a viewer is connected: the real display backend, capture
/// loop, status reports and peer connection, with a scripted screen and monitor.
/// </summary>
public sealed class CaptureLoopLossTests : IAsyncLifetime
{
    private readonly ScriptedScreen _screen = new();
    private readonly FakePower _power = new();
    private readonly ConcurrentQueue<Sent> _sent = new();
    private readonly ConcurrentQueue<string> _messages = new();
    private readonly DisplayBackend _display;
    private readonly WebRtcService _service;
    private readonly RTCPeerConnection _viewer = new(null);

    public CaptureLoopLossTests()
    {
        var log = TestLog.Create();
        _display = DisplayBackend.Open("test", log,
            () => _screen, () => new FakeKeyboardService(), () => new FakeMouseService(), () => _power);
        int encoders = 0;
        _service = new WebRtcService(
            log,
            message => { _messages.Enqueue(message); return Task.CompletedTask; },
            _display,
            _ => new RecordingEncoder(_sent, Interlocked.Increment(ref encoders)),
            screenCapture: _display.Screen,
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
        _display.Dispose();
        _viewer.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>State of screen and input in every report so far.</summary>
    private List<string> Reports() => _messages
        .Where(m => m.Contains("webrtc.display_status"))
        .Select(m =>
        {
            using var message = JsonDocument.Parse(m);
            var payload = message.RootElement.GetProperty("payload");
            string Read(string part) => payload.GetProperty(part).TryGetProperty("reason", out var reason)
                ? reason.GetString()!
                : payload.GetProperty(part).GetProperty("state").GetString()!;
            return $"{Read("screen")}/{Read("input")}";
        })
        .ToList();

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Waited too long: {what}");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task Sleep_and_waking_are_reported_and_the_video_continues_on_the_same_connection()
    {
        _screen.ShowOnce(64, 48, 10);
        _service.StartCaptureLoop();
        await Until(() => _sent.Any(s => s.Shade == 10), "the first picture");

        _power.IsAsleep = true;
        _screen.Answer(() => ScreenCaptureResult.New(new ScreenFrame(64, 48, 64 * 4)));
        await Until(() => Reports().Count == 2, "the report of the loss");
        _sent.Should().NotContain(s => s.Shade == 0, "a sleeping monitor's black picture is not a picture");

        _power.IsAsleep = false;
        _screen.ShowOnce(64, 48, 20);
        await Until(() => _sent.Any(s => s.Shade == 20), "the picture after waking");
        await Until(() => Reports().Count == 3, "the report of the return");

        Reports().Should().Equal("available/available", "no_picture/available", "available/available");
        _messages.Count(m => m.Contains("webrtc.answer")).Should().Be(1, "the connection stays the same");
        _sent.Select(s => s.Encoder).Distinct().Should().ContainSingle();
    }
}
