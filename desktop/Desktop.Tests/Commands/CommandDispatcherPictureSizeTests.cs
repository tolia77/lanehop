using System.Collections.Concurrent;
using System.Text.Json;
using Desktop.Commands;
using Desktop.Models;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Files;
using Desktop.Services.Video;
using Desktop.Tests.Commands.Fakes;
using Desktop.Tests.Services.Display;
using Desktop.Tests.Services.Video;
using FluentAssertions;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace Desktop.Tests.Commands;

/// <summary>A pointer move is read in the size of the picture that was really sent.</summary>
public sealed class CommandDispatcherPictureSizeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("desktop-tests-").FullName;
    private readonly LogService _log = TestLog.Create();
    private readonly ScriptedScreen _screen = new();
    private readonly FakeMouseService _mouse = new();
    private readonly ConcurrentQueue<Sent> _sent = new();
    private readonly AllowlistService _allowlist;
    private readonly DisplayBackend _display;
    private readonly CommandDispatcher _dispatcher;
    private readonly RTCPeerConnection _viewer = new(null);

    public CommandDispatcherPictureSizeTests()
    {
        _allowlist = new AllowlistService(_log, Path.Combine(_dir, "allowlist.json"));
        _display = DisplayBackend.Open("test", _log, () => _screen, () => new FakeKeyboardService(), () => _mouse);
        _dispatcher = new CommandDispatcher(
            new CommandJsonParser(), _log, _ => Task.CompletedTask, new FakeTerminalService(),
            new ProcessService(_log), new FakePowerService(), _display.Keyboard, _display.Mouse,
            new InputStateTracker(_log), _allowlist, _display, _display.Screen,
            fetchIceServers: () => Task.FromResult(new List<RTCIceServer>()),
            createEncoder: _ => new RecordingEncoder(_sent, 1));
    }

    public void Dispose()
    {
        _dispatcher.Dispose();
        _display.Dispose();
        _allowlist.Dispose();
        _viewer.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private Task SendAsync(string command, object payload) =>
        _dispatcher.HandleRequestAsync(new CommandJsonParser().ParseRequest(
            JsonSerializer.Serialize(new { command, payload })));

    [Fact]
    public async Task A_move_carries_the_size_of_the_last_picture_sent()
    {
        await SendAsync("mouse.move", new { X = 1, Y = 2 });

        await _viewer.createDataChannel("files-ctl");
        _viewer.addTrack(new MediaStreamTrack(new VideoFormat(VideoCodecsEnum.H264, 102), MediaStreamStatusEnum.RecvOnly));
        var offer = _viewer.createOffer();
        await _viewer.setLocalDescription(offer);
        await SendAsync("webrtc.offer", new { offer.sdp });
        _screen.ShowOnce(64, 48, 10);
        _dispatcher.WebRtcForTest.StartCaptureLoop();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (_dispatcher.WebRtcForTest.LastPictureSize is null && DateTime.UtcNow < deadline) await Task.Delay(5);

        await SendAsync("mouse.move", new { X = 3, Y = 4 });

        _mouse.MoveToCalls.Should().Equal((1, 2, null), (3, 4, new PictureSize(64, 48)));
    }
}
