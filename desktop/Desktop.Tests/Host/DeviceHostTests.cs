using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Desktop.Host;
using Desktop.Services;
using Desktop.Services.Interfaces;
using Desktop.Tests.Commands.Fakes;
using Desktop.WebSocket;
using FluentAssertions;

namespace Desktop.Tests.Host;

/// <summary>
/// The device works with no window: a real host talks to a local cable server, and Avalonia is never
/// started.
/// </summary>
public sealed class DeviceHostTests
{
    private static bool HasId(JsonElement message, string id) =>
        message.TryGetProperty("id", out var value) && value.GetString() == id;

    private static bool IsCommand(JsonElement message, string command) =>
        message.TryGetProperty("command", out var value) && value.GetString() == command;

    [Fact]
    public async Task Connects_runs_a_command_and_answers_it()
    {
        using var server = new CableServer();
        using var kit = new HostKit(server.CableUrl);

        kit.Host.Start().Should().BeTrue();
        await kit.ConnectedAsync();
        kit.Host.ConnectedSince.Should().NotBeNull();
        await server.CommandAsync("terminal.whoAmI", id: "1");

        var answer = await server.ReceiveAsync(m => HasId(m, "1"));
        answer.ToString().Should().Contain("fakeuser");
        kit.Clipboard.StartCalls.Should().Be(1);
        server.Connections.Should().Be(1);
    }

    [Fact]
    public async Task Starting_again_keeps_the_connection()
    {
        using var server = new CableServer();
        using var kit = new HostKit(server.CableUrl);
        kit.Host.Start();
        await kit.ConnectedAsync();

        kit.Host.Start().Should().BeTrue();
        await server.CommandAsync("terminal.whoAmI", id: "1");
        await server.ReceiveAsync(m => HasId(m, "1"));

        server.Connections.Should().Be(1);
        ((FakeTerminalService)kit.Terminal).WhoAmICalls.Should().Be(1);
    }

    [Fact]
    public async Task A_failed_first_connection_is_retried_until_it_succeeds()
    {
        var port = CableServer.FreePort();
        using var kit = new HostKit($"ws://127.0.0.1:{port}/cable");
        var rejected = false;
        kit.Host.SignedOut += _ => rejected = true;

        kit.Host.Start();
        await HostKit.UntilAsync(() => kit.Host.Connection == HostConnection.Reconnecting, "reconnecting");
        using var server = new CableServer(port);
        await kit.ConnectedAsync();

        server.Connections.Should().Be(1);
        rejected.Should().BeFalse();
    }

    [Fact]
    public void Without_a_sign_in_it_does_not_connect()
    {
        using var server = new CableServer();
        using var kit = new HostKit(server.CableUrl, signedIn: false);

        kit.Host.Start().Should().BeFalse();

        kit.Host.Connection.Should().Be(HostConnection.Disconnected);
        kit.Clipboard.StartCalls.Should().Be(1);
    }

    [Fact]
    public async Task Signing_out_leaves_no_connection_and_a_new_sign_in_makes_one()
    {
        using var server = new CableServer();
        using var kit = new HostKit(server.CableUrl);
        SignedOutReason? reason = null;
        kit.Host.SignedOut += r => reason = r;
        kit.Host.Start();
        await kit.ConnectedAsync();

        await kit.Host.SignOutAsync();

        reason.Should().Be(SignedOutReason.Requested);
        kit.Host.Connection.Should().Be(HostConnection.Disconnected);
        kit.Tokens.SignedIn.Should().BeFalse();
        await HostKit.UntilAsync(() => server.Live == 0, "disconnected");

        kit.Tokens.SignedIn = true;
        kit.Host.Start();
        await kit.ConnectedAsync();
        await HostKit.UntilAsync(() => server.Live == 1, "one connection");
        server.Connections.Should().Be(2);
    }

    [Fact]
    public async Task Signing_out_while_reconnecting_stops_the_attempts()
    {
        var port = CableServer.FreePort();
        using var kit = new HostKit($"ws://127.0.0.1:{port}/cable");
        kit.Host.Start();
        await HostKit.UntilAsync(() => kit.Host.Connection == HostConnection.Reconnecting, "reconnecting");

        await kit.Host.SignOutAsync();
        using var server = new CableServer(port);
        await Task.Delay(1500);

        server.Connections.Should().Be(0);
        kit.Host.Connection.Should().Be(HostConnection.Disconnected);
    }

    [Fact]
    public async Task A_refused_sign_in_ends_the_session()
    {
        using var server = new CableServer { RejectsSignIn = true };
        using var kit = new HostKit(server.CableUrl);
        var signedOut = new TaskCompletionSource<SignedOutReason>();
        kit.Host.SignedOut += r => signedOut.TrySetResult(r);

        kit.Host.Start();

        (await signedOut.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(SignedOutReason.SignInRejected);
    }

    [Fact]
    public async Task A_refusal_that_arrives_after_a_sign_out_does_not_end_the_session_again()
    {
        using var server = new CableServer { RejectsSignIn = true };
        using var kit = new HostKit(server.CableUrl);
        var refreshing = new TaskCompletionSource();
        var refusal = new TaskCompletionSource<bool>();
        kit.Refresh = () => { refreshing.TrySetResult(); return refusal.Task; };
        var reasons = new List<SignedOutReason>();
        kit.Host.SignedOut += reasons.Add;
        var rejections = 0;
        kit.WebSocket.SignInRejected += () => rejections++;
        kit.Host.Start();
        await refreshing.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await kit.Host.SignOutAsync();
        refusal.SetResult(false);
        await HostKit.UntilAsync(() => kit.Log.Snapshot().Any(l => l.Contains("Authentication failed")), "refused");
        await Task.Delay(100);

        rejections.Should().Be(0);
        reasons.Should().Equal(SignedOutReason.Requested);
    }

    [Fact]
    public void A_refusal_without_a_session_is_ignored()
    {
        using var kit = new HostKit("ws://127.0.0.1:1/cable");
        var signedOut = false;
        kit.Host.SignedOut += _ => signedOut = true;

        var rejected = (Action)typeof(WebSocketClient)
            .GetField(nameof(WebSocketClient.SignInRejected), BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(kit.WebSocket)!;
        rejected();

        signedOut.Should().BeFalse();
    }

    [Fact]
    public async Task An_unreachable_backend_is_not_a_refused_sign_in()
    {
        using var server = new CableServer { RejectsSignIn = true };
        using var kit = new HostKit(server.CableUrl);
        var signedOut = false;
        kit.Host.SignedOut += _ => signedOut = true;
        kit.Refresh = () =>
        {
            server.RejectsSignIn = false;
            throw new HttpRequestException("unreachable");
        };

        kit.Host.Start();
        await HostKit.UntilAsync(() => server.Connections == 2, "second attempt");
        await kit.ConnectedAsync();

        signedOut.Should().BeFalse();
    }

    [Fact]
    public async Task Input_runs_in_the_order_received()
    {
        using var server = new CableServer();
        using var kit = new HostKit(server.CableUrl);
        kit.Host.Start();
        await kit.ConnectedAsync();

        await server.CommandAsync("keyboard.press", new { key = 1, holdMs = 100 });
        await server.CommandAsync("keyboard.keyDown", new { key = 2 });
        await server.CommandAsync("keyboard.keyUp", new { key = 2 }, id: "last");
        await server.ReceiveAsync(m => HasId(m, "last"));

        kit.Steps.All.Should().Equal("press 1", "pressed 1", "down 2", "up 2");
    }

    [Fact]
    public async Task Losing_the_connection_ends_terminals_and_releases_input()
    {
        using var server = new CableServer();
        using var kit = new HostKit(server.CableUrl);
        kit.Host.Start();
        await kit.ConnectedAsync();
        await server.CommandAsync("keyboard.keyDown", new { key = 16 }, id: "1");
        await server.ReceiveAsync(m => HasId(m, "1"));

        await server.DropAsync();

        await HostKit.UntilAsync(() => kit.Steps.All.Contains("up 16"), "released");
        kit.Steps.All.Should().Contain("terminals");
    }

    [Fact]
    public async Task A_status_that_could_not_be_sent_follows_once_the_channel_is_confirmed()
    {
        using var server = new CableServer();
        using var kit = new HostKit(server.CableUrl);
        kit.Host.Start();
        await kit.ConnectedAsync();
        await server.CommandAsync("webrtc.offer", new { sdp = "v=0" }, permissions: new { see_screen = true });
        await server.ReceiveAsync(m => IsCommand(m, "webrtc.display_status"));

        server.Confirms = false;
        await server.DropAsync();
        await HostKit.UntilAsync(() => server.Connections == 2 && kit.Host.Connection == HostConnection.Connected, "reconnected");
        // Connected but not confirmed: the backend would drop this one.
        kit.Display.Change(CapabilityStatus.Unavailable(UnavailableReason.NoDisplay));
        kit.Log.Snapshot().Should().Contain(l => l.Contains("failed to send webrtc.display_status"));

        server.Confirms = true;
        await server.DropAsync();

        var status = await server.ReceiveAsync(m => IsCommand(m, "webrtc.display_status"));
        status.GetProperty("payload").GetProperty("screen").GetProperty("reason").GetString().Should().Be("no_display");
    }

    [Fact]
    public async Task A_connection_that_falls_silent_is_replaced_although_nobody_closes_it()
    {
        using var server = new CableServer();
        using var kit = new HostKit(server.CableUrl, silenceLimit: TimeSpan.FromSeconds(1));
        var silences = 0;
        kit.WebSocket.BackendSilent += () => silences++;
        kit.Host.Start();
        await kit.ConnectedAsync();
        await Task.Delay(1500);
        server.Connections.Should().Be(1, "pings count as messages");

        server.Frozen = true;
        await HostKit.UntilAsync(() => kit.Steps.All.Contains("terminals"), "dropped");
        // The new connection brings no message at all.
        await HostKit.UntilAsync(() => server.Connections == 3, "both dropped");
        silences.Should().Be(1);

        server.Frozen = false;
        await HostKit.UntilAsync(
            () => kit.Log.Snapshot().Count(l => l.Contains("subscription confirmed")) == 2, "subscribed again");
        await server.CommandAsync("terminal.whoAmI", id: "1");
        await server.ReceiveAsync(m => HasId(m, "1"));
    }

    [Fact]
    public async Task A_connection_attempt_without_an_answer_is_given_up_and_repeated()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start(); // accepts, and never says anything
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        using var kit = new HostKit($"ws://127.0.0.1:{port}/cable", silenceLimit: TimeSpan.FromMilliseconds(300));
        kit.Host.Start();

        await HostKit.UntilAsync(() => kit.Log.Snapshot().Any(l => l.Contains("attempt 2")), "a second attempt");

        listener.Stop();
        using var server = new CableServer(port);
        await kit.ConnectedAsync();
    }

    // Exit

    [Fact]
    public async Task Exit_finishes_the_running_input_command_then_releases_everything_in_order()
    {
        using var server = new CableServer();
        using var kit = new HostKit(server.CableUrl);
        using var release = new ManualResetEventSlim();
        kit.Display.FakeKeyboard.HoldPress = release;
        kit.Host.Start();
        await kit.ConnectedAsync();
        kit.WebSocket.ConnectionStatusChanged += connected => { if (!connected) kit.Steps.Add("connection"); };
        await server.CommandAsync("audio.start", id: "sound");
        await server.ReceiveAsync(m => HasId(m, "sound"));
        await server.CommandAsync("mouse.down", new { button = 0 });
        await server.CommandAsync("keyboard.keyDown", new { key = 16 });
        await server.CommandAsync("keyboard.press", new { key = 1 });
        await server.CommandAsync("keyboard.keyDown", new { key = 2 }); // waits, so it must never run
        await HostKit.UntilAsync(() => kit.Steps.All.Contains("press 1"), "pressing");

        var exit = Task.Run(kit.Host.Shutdown);
        await HostKit.UntilAsync(() => kit.Log.Snapshot().Any(l => l.Contains("shutting down")), "shutting down");
        await Task.Delay(50);
        kit.Steps.All.Should().Equal("down 16", "press 1");
        release.Set();
        await exit;

        kit.Steps.All.Should().Equal(
            "down 16", "press 1", "pressed 1", "up 16",
            "sound stopped", "sound capture", "terminals", "clipboard", "display", "connection");
        kit.Display.FakeMouse.MouseUpCalls.Should().Equal(0);
        await HostKit.UntilAsync(() => server.Live == 0, "disconnected");
    }

    [Fact]
    public async Task Exit_leaves_the_display_open_under_an_input_command_that_does_not_end()
    {
        using var server = new CableServer();
        using var kit = new HostKit(server.CableUrl);
        using var release = new ManualResetEventSlim();
        kit.Display.FakeKeyboard.HoldPress = release;
        kit.Host.Start();
        await kit.ConnectedAsync();
        await server.CommandAsync("keyboard.press", new { key = 1 });
        await HostKit.UntilAsync(() => kit.Steps.All.Contains("press 1"), "pressing");

        await Task.Run(kit.Host.Shutdown);

        kit.Steps.All.Should().Contain("clipboard").And.NotContain("display").And.NotContain("pressed 1");
        release.Set();
        await HostKit.UntilAsync(() => kit.Steps.All.Contains("pressed 1"), "pressed");
    }

    [Fact]
    public async Task Exit_goes_on_after_a_failure_and_happens_once()
    {
        using var server = new CableServer();
        using var kit = new HostKit(server.CableUrl);
        kit.Display.DisposeFailure = new InvalidOperationException("broken");
        kit.Host.Start();
        await kit.ConnectedAsync();

        await Task.WhenAll(Task.Run(kit.Host.Shutdown), Task.Run(kit.Host.Shutdown));

        kit.Steps.All.Count(s => s == "display").Should().Be(1);
        kit.Log.Snapshot().Should().Contain(l => l.Contains("releasing screen and input failed"));
        await HostKit.UntilAsync(() => server.Live == 0, "disconnected");
    }

    [Fact]
    public void Exit_does_not_wait_for_a_hung_step()
    {
        using var release = new ManualResetEventSlim();
        using var kit = new HostKit("ws://127.0.0.1:1/cable", terminal: new HungTerminal(release));
        var clock = Stopwatch.StartNew();

        kit.Host.Shutdown();

        clock.Elapsed.Should().BeLessThan(DeviceHost.ShutdownLimit + TimeSpan.FromSeconds(1));
        kit.Clipboard.Disposed.Should().BeTrue();
        kit.Steps.All.Should().Contain("display");
        release.Set();
    }

    private sealed class HungTerminal(ManualResetEventSlim release) : FakeTerminalService, ITerminalService
    {
        void ITerminalService.DisposeAllSessions() => release.Wait();
    }
}
