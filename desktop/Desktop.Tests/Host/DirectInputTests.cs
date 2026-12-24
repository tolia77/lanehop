using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Desktop.Host;
using Desktop.Services;
using Desktop.Services.Audio;
using Desktop.Tests.Commands.Fakes;
using Desktop.Tests.Permissions;
using Desktop.WebSocket;
using FluentAssertions;
using SIPSorcery.Net;

namespace Desktop.Tests.Host;

/// <summary>
/// Mouse and keyboard over the viewer's own data channel: a real host, dispatcher and connection
/// between two peers, next to a local cable server that carries what other viewers send.
/// </summary>
[Collection(nameof(GuestAccessTests))]
public sealed class DirectInputTests : IDisposable
{
    private const string Secret = "do-not-log-this";
    private static readonly object Owner = Permissions();

    private readonly CableServer _server = new();
    private readonly RTCPeerConnection _viewer = new(null);
    private readonly ConcurrentQueue<JsonElement> _answers = new();
    private HostKit _kit = null!;
    private RTCDataChannel _input = null!;
    private int _arrived;

    public void Dispose()
    {
        _viewer.Dispose();
        _kit.Dispose();
        _server.Dispose();
    }

    private static Dictionary<string, object?> Permissions(
        bool mouse = true, bool keyboard = true, string? viewer = "viewer", double? expiresIn = null) => new()
    {
        ["see_screen"] = true, ["access_mouse"] = mouse, ["access_keyboard"] = keyboard, ["access_terminal"] = true,
        ["manage_power"] = true, ["viewer_id"] = viewer, ["expires_in"] = expiresIn,
    };

    private HostKit.RecordingKeyboard Keyboard => _kit.Display.FakeKeyboard;
    private FakeMouseService Mouse => _kit.Display.FakeMouse;
    private string[] Keys => _kit.Steps.All.Where(s => char.IsDigit(s[^1])).ToArray();

    /// <summary>Connects the viewer. Returns once the device has the channel and, if expected, confirmed it.</summary>
    private async Task ConnectAsync(object? permissions, HostMode? mode = null, bool confirmed = true)
    {
        _kit = new HostKit(_server.CableUrl, mode: mode, acceptsOffers: true, apiUrl: $"http://127.0.0.1:{_server.Port}");
        // An answer sent before the subscription is confirmed would be lost.
        var subscribed = new TaskCompletionSource();
        _kit.WebSocket.Subscribed += () => subscribed.TrySetResult();
        // After the host's own listener, so what is counted is already in its queue.
        _kit.Dispatcher.DirectInputReceived += _ => Interlocked.Increment(ref _arrived);
        _kit.Host.Start();
        await subscribed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        _input = await _viewer.createDataChannel("input");
        _input.onmessage += (_, _, data) => _answers.Enqueue(JsonSerializer.Deserialize<JsonElement>(data));
        _viewer.onicecandidate += c =>
        {
            if (c is not null) _kit.Dispatcher.WebRtcForTest.HandleIceCandidate(c.candidate, c.sdpMid, c.sdpMLineIndex);
        };
        var offer = _viewer.createOffer();
        await _viewer.setLocalDescription(offer);
        await _server.CommandAsync("webrtc.offer", new { offer.sdp }, permissions: permissions);

        var answered = false;
        while (true)
        {
            var message = await _server.ReceiveAsync(m => m.TryGetProperty("command", out var c)
                && c.GetString() is "webrtc.answer" or "webrtc.ice_candidate");
            var payload = message.GetProperty("payload");
            if (payload.TryGetProperty("sdp", out var sdp))
            {
                _viewer.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.answer, sdp = sdp.GetString() })
                    .Should().Be(SetDescriptionResultEnum.OK);
                answered = true;
            }
            else
            {
                _viewer.addIceCandidate(new RTCIceCandidateInit
                {
                    candidate = payload.GetProperty("candidate").GetString(), sdpMid = "0",
                });
            }
            if (answered && _viewer.iceConnectionState is RTCIceConnectionState.connected) break;
            if (answered) await Task.Delay(100);
            if (answered && _viewer.connectionState == RTCPeerConnectionState.connected) break;
        }

        await HostKit.UntilAsync(() => _kit.Log.Snapshot().Any(l => l.Contains("ondatachannel label=input")), "the channel");
        if (confirmed) await HostKit.UntilAsync(() => _answers.Any(IsReady), "the confirmation");
    }

    private static bool IsReady(JsonElement message) =>
        message.TryGetProperty("command", out var command) && command.GetString() == "input.ready";

    private void Send(string command, object? payload = null, string? id = null) => _input.send(JsonSerializer.Serialize(
        id is null ? new { command, payload } : (object)new { id, command, payload }));

    private async Task<JsonElement> AnswerAsync(string id)
    {
        JsonElement[] found = [];
        await HostKit.UntilAsync(
            () => (found = _answers.Where(a => a.TryGetProperty("id", out var v) && v.GetString() == id).ToArray()).Length > 0,
            $"the answer to {id}");
        return found.Should().ContainSingle().Subject;
    }

    /// <summary>Everything sent on the channel before this has had its turn afterwards.</summary>
    private Task<JsonElement> CatchUpAsync()
    {
        var id = Guid.NewGuid().ToString();
        Send("mouse.scroll", new { clicks = 0 }, id);
        return AnswerAsync(id);
    }

    private Task RelayedAnswerAsync(string id) =>
        _server.ReceiveAsync(m => m.TryGetProperty("id", out var v) && v.GetString() == id);

    private static string Status(JsonElement answer) => answer.GetProperty("status").GetString()!;

    /// <summary>Makes the next press last until the returned event is set, so that what follows waits.</summary>
    private async Task<ManualResetEventSlim> HoldQueueAsync()
    {
        var release = new ManualResetEventSlim();
        Keyboard.HoldPress = release;
        Volatile.Write(ref _arrived, 0);
        await _server.CommandAsync("keyboard.press", new { key = 1 });
        await HostKit.UntilAsync(() => Keys.Contains("press 1"), "pressing");
        return release;
    }

    /// <summary>Waits until so many messages of the viewer arrived behind a held press.</summary>
    private Task QueuedAsync(int count) => HostKit.UntilAsync(() => Volatile.Read(ref _arrived) == count, $"{count} waiting");

    [Fact]
    public async Task Every_kind_of_input_runs_once_and_is_answered_on_the_channel_only()
    {
        await ConnectAsync(Owner);

        Send("mouse.move", new { X = 5, Y = 6 }, "move");
        Send("mouse.down", new { Button = 0 }, "down");
        Send("mouse.up", new { Button = 0 }, "up");
        Send("mouse.click", new { Button = 2 }, "click");
        Send("mouse.doubleClick", new { }, "double");
        Send("mouse.rightClick", null, "right");
        Send("mouse.scroll", new { Clicks = -3 }, "scroll");
        Send("keyboard.keyDown", new { Key = 65 }, "key down");
        Send("keyboard.keyUp", new { Key = 65 }, "key up");
        Send("keyboard.press", new { Key = 66, HoldMs = 1 }, "press");
        Send("keyboard.typeText", new { Text = "héllo 👋" }, "text");
        foreach (var id in new[] { "move", "down", "up", "click", "double", "right", "scroll", "key down", "key up", "press", "text" })
            Status(await AnswerAsync(id)).Should().Be("success", id);

        Mouse.MoveToCalls.Select(m => (m.x, m.y)).Should().Equal((5, 6));
        Mouse.MouseDownCalls.Should().Equal(0);
        Mouse.MouseUpCalls.Should().Equal(0);
        Mouse.ClickCalls.Select(c => c.button).Should().Equal(2, 1);
        Mouse.DoubleClickCalls.Should().ContainSingle();
        Mouse.ScrollCalls.Should().Equal(-3);
        Keys.Should().Equal("down 65", "up 65", "press 66", "pressed 66");
        Keyboard.Typed.Should().Be("héllo 👋");

        await _server.CommandAsync("mouse.scroll", new { clicks = 1 }, id: "relayed");
        var relayed = new List<string>();
        await _server.ReceiveAsync(m =>
        {
            if (m.TryGetProperty("id", out var id)) relayed.Add(id.GetString()!);
            return relayed.Contains("relayed");
        });
        relayed.Should().Equal("relayed");
    }

    [Fact]
    public async Task Input_that_fails_is_answered_with_the_error_and_input_without_an_id_not_at_all()
    {
        await ConnectAsync(Owner);
        var before = _answers.Count;

        Send("keyboard.keyDown", new { Key = 65 });
        Send("keyboard.keyDown", new { Key = "not a number" });
        Send("keyboard.keyDown", new { Key = "not a number" }, "fails");

        var answer = await AnswerAsync("fails");
        Status(answer).Should().Be("error");
        answer.GetProperty("error").GetString().Should().NotBeNullOrEmpty();
        _answers.Should().HaveCount(before + 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_offer_that_does_not_say_who_connects_gets_no_direct_input(bool withPermissions)
    {
        await ConnectAsync(withPermissions ? Permissions(viewer: null) : null, confirmed: false);
        await HostKit.UntilAsync(() => _input.readyState == RTCDataChannelState.open, "open");

        Send("mouse.scroll", new { clicks = 1 }, "1");
        await Task.Delay(500);

        _answers.Should().BeEmpty();
        Mouse.ScrollCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task Closing_the_connection_releases_what_it_holds_and_leaves_the_other_viewers_keys()
    {
        await ConnectAsync(Owner);
        Send("keyboard.keyDown", new { Key = 17 });
        Send("mouse.down", new { Button = 0 });
        await CatchUpAsync();
        await _server.CommandAsync("keyboard.keyDown", new { key = 16 }, id: "shift");
        await RelayedAnswerAsync("shift");

        _viewer.close();

        await HostKit.UntilAsync(() => Keys.Contains("up 17"), "released");
        await _server.CommandAsync("mouse.scroll", new { clicks = 1 }, id: "after");
        await RelayedAnswerAsync("after");
        Keys.Should().Equal("down 17", "down 16", "up 17");
        Mouse.MouseUpCalls.Should().Equal(0);
    }

    [Theory]
    [InlineData(RTCPeerConnectionState.disconnected, true)]
    [InlineData(RTCPeerConnectionState.failed, false)]
    public async Task Losing_the_viewer_releases_held_input_and_drops_what_waits(RTCPeerConnectionState state, bool usableAfter)
    {
        await ConnectAsync(Owner);
        Send("keyboard.keyDown", new { Key = 17 });
        await CatchUpAsync();
        using var release = await HoldQueueAsync();
        Send("keyboard.keyDown", new { Key = 2 });
        await QueuedAsync(1);

        var service = _kit.Dispatcher.WebRtcForTest;
        var peer = typeof(WebRtcService).GetField("_pc", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!;
        var changed = (Action<RTCPeerConnectionState>)typeof(RTCPeerConnection)
            .GetField(nameof(RTCPeerConnection.onconnectionstatechange), BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(peer)!;
        changed(state);

        Keys.Should().Equal("down 17", "press 1", "up 17");
        Send("keyboard.keyDown", new { Key = 3 }, "later");
        release.Set();
        if (usableAfter) Status(await AnswerAsync("later")).Should().Be("success");
        await _server.CommandAsync("mouse.scroll", new { clicks = 1 }, id: "after");
        await RelayedAnswerAsync("after");
        Keys.Should().NotContain("down 2");
        Keys.Contains("down 3").Should().Be(usableAfter);
    }

    [Fact]
    public async Task A_press_that_waits_when_the_connection_ends_never_runs()
    {
        await ConnectAsync(Owner);
        using var release = await HoldQueueAsync();
        Send("keyboard.keyDown", new { Key = 2 });
        Send("keyboard.press", new { Key = 3 });
        await QueuedAsync(2);

        await _server.CommandAsync("webrtc.stop", id: "stop");
        await RelayedAnswerAsync("stop");
        release.Set();
        await _server.CommandAsync("mouse.scroll", new { clicks = 1 }, id: "after");
        await RelayedAnswerAsync("after");

        Keys.Should().Equal("press 1", "pressed 1");
    }

    [Fact]
    public async Task A_guest_with_the_mouse_only_moves_it_and_presses_no_key()
    {
        await ConnectAsync(Permissions(keyboard: false));

        Send("keyboard.keyDown", new { Key = 65 }, "key");
        Send("keyboard.press", new { Key = 65 });
        Send("keyboard.typeText", new { Text = Secret }, "text");
        Send("mouse.move", new { X = 1, Y = 2 }, "move");

        Status(await AnswerAsync("move")).Should().Be("success");
        Status(await AnswerAsync("key")).Should().Be("error");
        Status(await AnswerAsync("text")).Should().Be("error");
        Keys.Should().BeEmpty();
        Keyboard.Typed.Should().BeEmpty();
        Mouse.MoveToCalls.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_withdrawn_or_expired_permission_stops_waiting_presses_and_releases_held_keys(bool expires)
    {
        await ConnectAsync(expires ? Permissions(expiresIn: 4) : Owner);
        Send("keyboard.keyDown", new { Key = 17 });
        await CatchUpAsync();
        using var release = await HoldQueueAsync();
        Send("keyboard.keyDown", new { Key = 2 });
        Send("keyboard.press", new { Key = 3 });
        Send("keyboard.keyDown", new { Key = 4 }, "waiting");
        await QueuedAsync(3);

        if (!expires)
        {
            await _server.CommandAsync("permissions.update", new
            {
                recipient_user_id = "viewer", permissions = Permissions(keyboard: false),
            });
        }
        await HostKit.UntilAsync(() => Keys.Contains("up 17"), "released");
        release.Set();

        if (expires)
        {
            await HostKit.UntilAsync(() => !_kit.Dispatcher.WebRtcForTest.HasPeerForTest, "the end of the session");
            await _server.CommandAsync("mouse.scroll", new { clicks = 1 }, id: "after");
            await RelayedAnswerAsync("after");
        }
        else
        {
            Status(await AnswerAsync("waiting")).Should().Be("error");
            await CatchUpAsync(); // the mouse still works
        }
        Keys.Should().Equal("down 17", "press 1", "up 17", "pressed 1");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Any_other_command_is_refused_from_the_owner_too(bool loginScreen)
    {
        await ConnectAsync(Owner, loginScreen ? HostMode.LoginScreen : HostMode.UserSession);

        foreach (var command in new[]
                 {
                     "terminal.runCommand", "terminal.whoAmI", "power.shutdown", "webrtc.stop", "webrtc.offer",
                     "permissions.update", "audio.start", "device.deleted", "mouse", Secret,
                 })
        {
            Send(command, new { permissions = new { } });
            Send(command, new { permissions = new { }, text = Secret }, command);
            Status(await AnswerAsync(command)).Should().Be("error", command);
        }

        ((FakeTerminalService)_kit.Terminal).WhoAmICalls.Should().Be(0);
        _kit.Power.Calls.Should().BeEmpty();
        _kit.Audio.Status.Should().Be(AudioCaptureStatus.Off);
        _kit.Dispatcher.WebRtcForTest.HasPeerForTest.Should().BeTrue();
        _kit.Dispatcher.WebRtcForTest.Permissions.AccessMouse.Should().BeTrue();
        _kit.Tokens.SignedIn.Should().BeTrue();
        _kit.Log.Snapshot().Should().NotContain(l => l.Contains(Secret));
        await CatchUpAsync();
    }

    [Fact]
    public async Task Bad_data_is_ignored_and_the_next_input_runs()
    {
        await ConnectAsync(Owner);
        var before = _answers.Count;

        _input.send($"{Secret} is not JSON");
        _input.send(Encoding.UTF8.GetBytes($$"""{"command":"mouse.scroll","payload":{"clicks":9},"id":"{{Secret}}"}"""));
        foreach (var text in new[] { "[]", "null", "\"text\"", "{}", """{"id":"1"}""", """{"id":"2","command":5}""", """{"id":"3","command":""}""" })
            _input.send(text);
        _input.send($$"""{"command":"mouse.{{Secret}}"}""");
        Send("keyboard.keyDown", new { key = Secret });
        Send("mouse.down", new { button = Secret });
        await CatchUpAsync();

        _answers.Should().HaveCount(before + 1);
        Mouse.ScrollCalls.Should().Equal(0);
        Keys.Should().BeEmpty();
        _kit.Log.Snapshot().Should().Contain(l => l.Contains("input: ignored a message (not JSON"))
            .And.NotContain(l => l.Contains(Secret));
    }

    [Fact]
    public async Task Typed_text_is_in_no_log_whether_it_works_or_fails()
    {
        await ConnectAsync(Owner);
        Send("keyboard.typeText", new { Text = Secret }, "works");
        await AnswerAsync("works");
        Keyboard.TypeFailure = new InvalidOperationException($"cannot type {Secret}");
        Send("keyboard.typeText", new { Text = Secret }, "fails");
        Status(await AnswerAsync("fails")).Should().Be("error");
        await _server.CommandAsync("keyboard.typeText", new { text = Secret }, id: "relayed");
        await RelayedAnswerAsync("relayed");

        _kit.Log.Snapshot().Should().Contain(l => l.Contains("keyboard.typeText")).And.NotContain(l => l.Contains(Secret));
    }

    [Fact]
    public async Task Two_viewers_both_move_the_mouse()
    {
        await ConnectAsync(Permissions(keyboard: false));

        Send("mouse.move", new { X = 1, Y = 1 }, "direct");
        await AnswerAsync("direct");
        await _server.CommandAsync("mouse.move", new { X = 2, Y = 2 }, id: "relayed");
        await RelayedAnswerAsync("relayed");
        Send("mouse.move", new { X = 3, Y = 3 }, "again");
        await AnswerAsync("again");

        Mouse.MoveToCalls.Select(m => m.x).Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task Many_mixed_inputs_run_in_the_order_sent()
    {
        await ConnectAsync(Owner);
        var expected = new List<string>();
        for (var i = 0; i < 100; i++)
        {
            Send("mouse.move", new { X = i, Y = 0 });
            Send(i % 2 == 0 ? "keyboard.keyDown" : "keyboard.keyUp", new { Key = i / 2 + 10 });
            Send("mouse.click", new { Button = i, DelayMs = 0 });
            expected.Add($"{(i % 2 == 0 ? "down" : "up")} {i / 2 + 10}");
        }
        await CatchUpAsync();

        Mouse.MoveToCalls.Select(m => m.x).Should().Equal(Enumerable.Range(0, 100));
        Mouse.ClickCalls.Select(c => c.button).Should().Equal(Enumerable.Range(0, 100));
        Keys.Should().Equal(expected);
    }

    [Fact]
    public async Task A_long_text_in_parts_is_typed_completely()
    {
        await ConnectAsync(Owner);
        var text = string.Concat(Enumerable.Range(0, 30_000).Select(i => $"{i:D8}ж\n"));
        var parts = text.Chunk(16_000).Select(part => new string(part)).ToList();

        foreach (var part in parts) Send("keyboard.typeText", new { Text = part }, "text");

        await HostKit.UntilAsync(() => _answers.Count(a => a.TryGetProperty("id", out _)) == parts.Count, "every answer");
        _answers.Where(a => a.TryGetProperty("id", out _)).Select(Status).Should().OnlyContain(s => s == "success");
        (Keyboard.Typed == text).Should().BeTrue();
        text.Length.Should().Be(300_000);
    }

    [Fact]
    public async Task Losing_the_backend_releases_relayed_input_only()
    {
        await ConnectAsync(Owner);
        Send("keyboard.keyDown", new { Key = 17 });
        await CatchUpAsync();
        await _server.CommandAsync("keyboard.keyDown", new { key = 16 }, id: "shift");
        await RelayedAnswerAsync("shift");

        await _server.DropAsync();
        await HostKit.UntilAsync(() => Keys.Contains("up 16"), "released");

        Send("keyboard.keyUp", new { Key = 17 }, "own");
        Status(await AnswerAsync("own")).Should().Be("success");
        Keys.Should().Equal("down 17", "down 16", "up 16", "up 17");
    }

    [Theory]
    [InlineData(SignedOutReason.Requested)]
    [InlineData(SignedOutReason.DeviceRemoved)]
    [InlineData(SignedOutReason.SignInRejected)]
    public async Task The_end_of_the_sign_in_ends_the_whole_session(SignedOutReason reason)
    {
        await ConnectAsync(Owner);
        var signedOut = new TaskCompletionSource<SignedOutReason>();
        _kit.Host.SignedOut += r => signedOut.TrySetResult(r);
        Send("keyboard.keyDown", new { Key = 17 });
        await CatchUpAsync();
        using var release = await HoldQueueAsync();
        Send("keyboard.keyDown", new { Key = 2 });
        await QueuedAsync(1);
        await _server.CommandAsync("keyboard.keyDown", new { key = 3 });
        await _server.CommandAsync("terminal.whoAmI", id: "arrived");
        await RelayedAnswerAsync("arrived");

        switch (reason)
        {
            case SignedOutReason.Requested:
                await _kit.Host.SignOutAsync();
                break;
            case SignedOutReason.DeviceRemoved:
                await _server.CommandAsync("device.deleted");
                break;
            default:
                ((Action)typeof(WebSocketClient)
                    .GetField(nameof(WebSocketClient.SignInRejected), BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(_kit.WebSocket)!)();
                break;
        }

        (await signedOut.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(reason);
        _kit.Dispatcher.WebRtcForTest.HasPeerForTest.Should().BeFalse();
        Keys.Should().Equal("down 17", "press 1", "up 17");
        release.Set();
        await HostKit.UntilAsync(() => Keys.Contains("pressed 1"), "pressed");
        await Task.Delay(200);
        Keys.Should().Equal("down 17", "press 1", "up 17", "pressed 1");
    }

    [Fact]
    public async Task A_second_input_channel_is_ignored()
    {
        await ConnectAsync(Owner);
        var second = await _viewer.createDataChannel("input");
        await HostKit.UntilAsync(() => _kit.Log.Snapshot().Any(l => l.Contains("ignored a second channel")), "ignored");

        second.send(JsonSerializer.Serialize(new { command = "mouse.scroll", payload = new { clicks = 7 } }));
        await CatchUpAsync();
        await Task.Delay(100);

        Mouse.ScrollCalls.Should().Equal(0);
    }
}
