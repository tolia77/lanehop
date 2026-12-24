using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Desktop.Commands;
using Desktop.Host;
using Desktop.Models;
using Desktop.Services;
using Desktop.Services.Clipboard;
using Desktop.Services.Files;
using Desktop.Tests.Clipboard;
using Desktop.Tests.Commands.Fakes;
using Desktop.Tests.Services.Display;
using FluentAssertions;
using SIPSorcery.Net;

namespace Desktop.Tests.Permissions;

/// <summary>
/// What an owner reaches of the files and the clipboard in each mode, over a real connection between
/// two peers and through the real dispatcher.
/// </summary>
[Collection(nameof(GuestAccessTests))]
public sealed class LoginScreenAccessTests : IDisposable
{
    private const string Origin = "3cd02048-ac71-48b5-9c0a-342640f51b89";

    private static readonly object Owner = new
    {
        see_screen = true, access_mouse = true, access_keyboard = true, access_terminal = true, manage_power = true,
        access_clipboard = true, files_read = true, files_write = true, viewer_id = "owner",
    };

    private readonly string _dir = Directory.CreateTempSubdirectory("desktop-tests-").FullName;
    private readonly LogService _log = TestLog.Create();
    // Works, so that only the permissions stand in the way.
    private readonly FakeClipboard _clipboard = new() { Text = "copied before" };
    private readonly ConcurrentQueue<JsonElement> _signals = new();
    private readonly ConcurrentQueue<JsonElement> _files = new();
    private readonly ConcurrentQueue<JsonElement> _texts = new();
    private readonly RTCPeerConnection _viewer = new(null);
    private readonly AllowlistService _allowlist;
    private readonly string _root;
    private CommandDispatcher? _dispatcher;
    private RTCDataChannel _filesChannel = null!;
    private RTCDataChannel _clipboardChannel = null!;

    public LoginScreenAccessTests()
    {
        _allowlist = new AllowlistService(_log, Path.Combine(_dir, "allowlist.json"));
        _allowlist.SaveRoots([Directory.CreateDirectory(Path.Combine(_dir, "root")).FullName]).IsSuccess.Should().BeTrue();
        _root = _allowlist.GetRoots().Single();
    }

    public void Dispose()
    {
        _dispatcher?.Dispose();
        _viewer.Dispose();
        _allowlist.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Waited too long: {what}");
            await Task.Delay(10);
        }
    }

    private Task CommandAsync(string command, object payload) => _dispatcher!.HandleRequestAsync(new BaseRequest
    {
        Command = command,
        Payload = JsonSerializer.SerializeToElement(payload),
        Permissions = JsonSerializer.SerializeToElement(Owner),
    });

    private async Task ConnectAsync(HostMode mode, ISystemClipboard? clipboard = null)
    {
        var sync = new ClipboardSyncService(
            clipboard ?? _clipboard, new ClipboardLoopGate(new SystemClock()),
            new ClipboardSettingsStore(Path.Combine(_dir, "clipboard.json")), _log);
        _dispatcher = new CommandDispatcher(
            new CommandJsonParser(), _log,
            message =>
            {
                using var envelope = JsonDocument.Parse(message);
                using var data = JsonDocument.Parse(envelope.RootElement.GetProperty("data").GetString()!);
                _signals.Enqueue(data.RootElement.Clone());
                return Task.CompletedTask;
            },
            new FakeTerminalService(), new ProcessService(_log), new FakePowerService(), new FakeKeyboardService(),
            new FakeMouseService(), new InputStateTracker(_log), _allowlist, new ChangingDisplay(),
            clipboardSync: sync, fetchIceServers: () => Task.FromResult(new List<RTCIceServer>()), mode: mode);

        _filesChannel = await _viewer.createDataChannel("files-ctl");
        _filesChannel.onmessage += (_, _, data) => _files.Enqueue(Parse(data));
        _clipboardChannel = await _viewer.createDataChannel("clipboard");
        _clipboardChannel.onmessage += (_, _, data) => _texts.Enqueue(Parse(data));
        _viewer.onicecandidate += c =>
        {
            if (c is not null) _dispatcher.WebRtcForTest.HandleIceCandidate(c.candidate, c.sdpMid, c.sdpMLineIndex);
        };

        var offer = _viewer.createOffer();
        await _viewer.setLocalDescription(offer);
        await CommandAsync("webrtc.offer", new { offer.sdp });
        await Until(() => Signals("webrtc.answer").Any(), "the answer");
        _viewer.setRemoteDescription(new RTCSessionDescriptionInit
        {
            type = RTCSdpType.answer,
            sdp = Signals("webrtc.answer").First().GetProperty("sdp").GetString(),
        }).Should().Be(SetDescriptionResultEnum.OK);

        var added = 0;
        await Until(() =>
        {
            foreach (var candidate in Signals("webrtc.ice_candidate").Skip(added).ToList())
            {
                added++;
                _viewer.addIceCandidate(new RTCIceCandidateInit
                {
                    candidate = candidate.GetProperty("candidate").GetString(), sdpMid = "0",
                });
            }
            return Announcements() > 0 && _dispatcher.WebRtcForTest.FilesCtlChannel is not null;
        }, "the channels");
    }

    private static JsonElement Parse(byte[] data) => JsonSerializer.Deserialize<JsonElement>(data);

    private IEnumerable<JsonElement> Signals(string command) => _signals
        .Where(s => s.TryGetProperty("command", out var value) && value.GetString() == command)
        .Select(s => s.GetProperty("payload"));

    private IEnumerable<JsonElement> Envelopes(string kind) =>
        _texts.Where(t => t.GetProperty("kind").GetString() == kind);

    private int Announcements() => Envelopes("capabilities").Count();

    /// <summary>The status of the answer, or its error code.</summary>
    private async Task<string> FileRequestAsync(string command, object? payload = null)
    {
        var id = Guid.NewGuid().ToString();
        _filesChannel.send(JsonSerializer.Serialize(new { id, command, payload = payload ?? new { } }));
        JsonElement[] answers = [];
        await Until(() => (answers = _files.Where(f => f.GetProperty("id").GetString() == id).ToArray()).Length > 0, command);
        return answers[0].TryGetProperty("error", out var error)
            ? error.GetProperty("code").GetString()!
            : answers[0].GetProperty("status").GetString()!;
    }

    private Task<string> MakeDirectoryAsync() => FileRequestAsync("files.mkdir", new { parentPath = _root, name = "made" });

    private void SendText(string text)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 8);
        _clipboardChannel.send(JsonSerializer.Serialize(new
        {
            kind = "set", content = text, originId = Origin, seq = 1, ts = 1,
            contentHash = Convert.ToHexString(hash).ToLowerInvariant(),
        }));
    }

    /// <summary>The device answers this, and messages arrive in order: everything before it is here too.</summary>
    private async Task CatchUpAsync()
    {
        var before = Announcements();
        _clipboardChannel.send(JsonSerializer.Serialize(new
        {
            kind = "capabilities", originId = Origin, outboundEnabled = true, inboundEnabled = true,
            maxBytes = 1, protocolVersion = "1.0", seq = 1, ts = 1,
        }));
        await Until(() => Announcements() > before, "the device's answer");
    }

    [Fact]
    public async Task At_the_login_screen_every_file_request_is_refused()
    {
        await ConnectAsync(HostMode.LoginScreen);

        foreach (var command in new[]
                 {
                     "files.listRoots", "files.list", "files.download.begin", "files.transfer.cancel", "files.rename",
                     "files.delete", "files.move", "files.copy", "files.upload.begin", "files.upload.complete",
                 })
        {
            (await FileRequestAsync(command, new { path = _root })).Should().Be("PERMISSION_DENIED", command);
        }

        (await MakeDirectoryAsync()).Should().Be("PERMISSION_DENIED");
        (await FileRequestAsync("files.addedLater")).Should().Be("UNKNOWN_COMMAND");
        Directory.EnumerateFileSystemEntries(_root).Should().BeEmpty();
    }

    /// <summary>
    /// The permissions refuse every known request before a handler is looked up, so the answers
    /// cannot show whether the channel has any.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_a_user_session_gives_the_file_channel_its_handlers(bool loginScreen)
    {
        await ConnectAsync(loginScreen ? HostMode.LoginScreen : HostMode.UserSession);

        var channel = _dispatcher!.WebRtcForTest.FilesCtlChannel!;
        var handlers = (IEnumerable)channel.GetType()
            .GetField("_handlers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(channel)!;

        handlers.Cast<object>().Any().Should().Be(!loginScreen);
    }

    [Fact]
    public async Task At_the_login_screen_no_text_passes_in_either_direction()
    {
        await ConnectAsync(HostMode.LoginScreen);

        _clipboard.Raise("copied now");
        SendText("from the browser");
        await CatchUpAsync();

        Envelopes("set").Should().BeEmpty();
        Envelopes("refused").Should().ContainSingle().Which.GetProperty("reason").GetString().Should().Be("PERMISSION_DENIED");
        _clipboard.Writes.Should().BeEmpty();
        _log.Snapshot().Should().NotContain(l => l.Contains("from the browser") || l.Contains("copied"));
    }

    [Fact]
    public async Task At_the_login_screen_granting_more_changes_only_mouse_and_keyboard()
    {
        await ConnectAsync(HostMode.LoginScreen);
        PeerPermissionsShouldBe(mouse: true);

        await CommandAsync("permissions.update", new
        {
            recipient_user_id = "owner",
            permissions = new { see_screen = true, access_keyboard = true, access_clipboard = true, files_read = true, files_write = true },
        });
        SendText("from the browser");
        await CatchUpAsync();

        PeerPermissionsShouldBe(mouse: false);
        (await MakeDirectoryAsync()).Should().Be("PERMISSION_DENIED");
        _clipboard.Writes.Should().BeEmpty();

        void PeerPermissionsShouldBe(bool mouse)
        {
            var permissions = _dispatcher!.WebRtcForTest.Permissions;
            permissions.AccessMouse.Should().Be(mouse);
            permissions.AccessKeyboard.Should().BeTrue();
            permissions.AccessClipboard.Should().BeFalse();
        }
    }

    [Fact]
    public async Task The_browser_learns_that_the_clipboard_waits_for_a_sign_in()
    {
        await ConnectAsync(HostMode.LoginScreen, new UnavailableClipboard(UnavailableReason.LoginScreen));

        SendText("from the browser");
        await CatchUpAsync();

        var status = Signals("webrtc.clipboard_status").Should().ContainSingle().Subject;
        status.GetProperty("state").GetString().Should().Be("unavailable");
        status.GetProperty("reason").GetString().Should().Be("login_screen");
        Envelopes("refused").Should().ContainSingle();
        Envelopes("set").Should().BeEmpty();
    }

    [Fact]
    public async Task In_a_user_session_files_and_clipboard_work()
    {
        await ConnectAsync(HostMode.UserSession);

        (await MakeDirectoryAsync()).Should().Be("success");
        SendText("from the browser");
        await CatchUpAsync();
        await Until(() => _clipboard.Writes.Count > 0, "the text");

        Directory.Exists(Path.Combine(_root, "made")).Should().BeTrue();
        _clipboard.Writes.Should().Equal("from the browser");
        Envelopes("set").Select(t => t.GetProperty("content").GetString()).Should().Equal("copied before");
    }
}
