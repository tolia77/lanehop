using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Avalonia.Headless;
using Desktop.Services;
using Desktop.Services.Clipboard;
using Desktop.Tests.AppStart;
using Desktop.Tests.Clipboard;
using Desktop.Tests.Services.Display;
using FluentAssertions;
using SIPSorcery.Net;

namespace Desktop.Tests.Permissions;

/// <summary>
/// What a viewer receives from the device's clipboard, over a real connection between two peers.
/// </summary>
[Collection(nameof(StartupTests))]
public sealed class GuestClipboardTests : IDisposable
{
    private readonly string _settingsPath = Path.Combine(Path.GetTempPath(), $"clip-{Guid.NewGuid():N}.json");
    private readonly FakeClipboardWatcher _watcher = new();
    private readonly ConcurrentQueue<string> _received = new();
    private readonly TaskCompletionSource<string> _answer = new();
    private readonly ConcurrentQueue<string> _candidates = new();
    private readonly RTCPeerConnection _viewer = new(null);
    private readonly WebRtcService _service;

    public GuestClipboardTests()
    {
        var log = TestLog.Create();
        var clipboard = new ClipboardSyncService(
            _watcher, new ClipboardLoopGate(new SystemClock()), new ClipboardSettingsStore(_settingsPath), log)
        {
            TestReadCurrentClipboardOverride = () => Task.FromResult<string?>("copied before"),
        };
        _service = new WebRtcService(
            log,
            message =>
            {
                using var json = JsonDocument.Parse(message);
                var payload = json.RootElement.GetProperty("payload");
                switch (json.RootElement.GetProperty("command").GetString())
                {
                    case "webrtc.answer":
                        _answer.TrySetResult(payload.GetProperty("sdp").GetString()!);
                        break;
                    case "webrtc.ice_candidate":
                        _candidates.Enqueue(payload.GetProperty("candidate").GetString()!);
                        break;
                }
                return Task.CompletedTask;
            },
            new ChangingDisplay(),
            clipboardSync: clipboard,
            fetchIceServers: () => Task.FromResult(new List<RTCIceServer>()));
    }

    /// <summary>
    /// Runs with an app and its UI thread: connecting the clipboard checks that it does not happen
    /// on that thread, and without an app every thread counts as it.
    /// </summary>
    private static async Task WithAppAsync(Func<Task> test)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(StartupTests.StylesOnlyApp));
        await session.Dispatch(async () =>
        {
            await test();
            return true;
        }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
    }

    public void Dispose()
    {
        _service.Dispose();
        _viewer.Dispose();
        File.Delete(_settingsPath);
    }

    private static JsonElement Permissions(bool clipboard) =>
        JsonSerializer.SerializeToElement(new { see_screen = true, access_clipboard = clipboard });

    private List<string> Texts() => _received
        .Select(m => JsonDocument.Parse(m).RootElement)
        .Where(m => m.GetProperty("kind").GetString() == "set")
        .Select(m => m.GetProperty("content").GetString()!)
        .ToList();

    private int Announcements() => _received.Count(m => m.Contains("\"capabilities\""));

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Waited too long: {what}");
            await Task.Delay(10);
        }
    }

    private async Task<RTCDataChannel> ConnectAsync(bool clipboardPermitted)
    {
        var channel = await _viewer.createDataChannel("clipboard");
        channel.onmessage += (_, _, data) => _received.Enqueue(Encoding.UTF8.GetString(data));
        _viewer.onicecandidate += c =>
        {
            if (c is not null) _service.HandleIceCandidate(c.candidate, c.sdpMid, c.sdpMLineIndex);
        };
        var offer = _viewer.createOffer();
        await _viewer.setLocalDescription(offer);
        await _service.HandleOfferAsync(offer.sdp, Permissions(clipboardPermitted));
        var answer = await _answer.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _viewer.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.answer, sdp = answer })
            .Should().Be(SetDescriptionResultEnum.OK);
        await Until(() =>
        {
            while (_candidates.TryDequeue(out var candidate))
                _viewer.addIceCandidate(new RTCIceCandidateInit { candidate = candidate, sdpMid = "0" });
            return Announcements() > 0;
        }, "the clipboard channel");
        return channel;
    }

    /// <summary>
    /// The device answers this with a message of its own. Messages arrive in order, so everything
    /// sent before it has arrived too.
    /// </summary>
    private async Task CatchUpAsync(RTCDataChannel channel)
    {
        int before = Announcements();
        channel.send("""{"kind":"capabilities","originId":"3cd02048-ac71-48b5-9c0a-342640f51b89","outboundEnabled":true,"inboundEnabled":true,"maxBytes":1,"protocolVersion":"1.0","seq":1,"ts":1}""");
        await Until(() => Announcements() > before, "the device's answer");
    }

    [Fact]
    public Task A_viewer_with_the_permission_receives_what_is_copied() => WithAppAsync(async () =>
    {
        var channel = await ConnectAsync(clipboardPermitted: true);

        _watcher.Raise("copied now");
        await CatchUpAsync(channel);

        Texts().Should().Equal("copied before", "copied now");
    });

    [Fact]
    public Task A_guest_without_the_permission_receives_nothing() => WithAppAsync(async () =>
    {
        var channel = await ConnectAsync(clipboardPermitted: false);

        _watcher.Raise("copied now");
        await CatchUpAsync(channel);

        Texts().Should().BeEmpty();
    });

    [Fact]
    public Task A_permission_changed_during_the_connection_counts_at_once() => WithAppAsync(async () =>
    {
        var channel = await ConnectAsync(clipboardPermitted: false);
        _watcher.Raise("before");

        _service.UpdatePermissions(WebRtcService.ParsePermissionsSnapshot(Permissions(clipboard: true)));
        _watcher.Raise("granted");
        _service.UpdatePermissions(WebRtcService.ParsePermissionsSnapshot(Permissions(clipboard: false)));
        _watcher.Raise("withdrawn");
        await CatchUpAsync(channel);

        Texts().Should().Equal("granted");
    });
}
