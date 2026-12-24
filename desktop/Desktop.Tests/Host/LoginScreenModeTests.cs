using System.Text.Json;
using Desktop.Host;
using Desktop.Services.Audio;
using Desktop.Services.Permissions;
using Desktop.Tests.Commands.Fakes;
using FluentAssertions;

namespace Desktop.Tests.Host;

/// <summary>Which commands a host in login-screen mode runs. Files and clipboard: LoginScreenAccessTests.</summary>
public sealed class LoginScreenModeTests : IDisposable
{
    private const string Secret = "do-not-log-this";

    private readonly CableServer _server = new();
    private readonly HostKit _kit;

    public LoginScreenModeTests() => _kit = new HostKit(_server.CableUrl, mode: HostMode.LoginScreen);

    public void Dispose()
    {
        _kit.Dispose();
        _server.Dispose();
    }

    private FakeTerminalService Terminal => (FakeTerminalService)_kit.Terminal;

    private Task StartAsync()
    {
        _kit.Host.Start();
        return _kit.ConnectedAsync();
    }

    private Task<JsonElement> AnswerAsync(string id) =>
        _server.ReceiveAsync(m => m.TryGetProperty("id", out var value) && value.GetString() == id);

    private async Task<JsonElement> RunAsync(string command, object? payload = null)
    {
        await _server.CommandAsync(command, payload, id: command);
        return await AnswerAsync(command);
    }

    private void NothingRan()
    {
        Terminal.ExecuteCalls.Should().BeEmpty();
        Terminal.WhoAmICalls.Should().Be(0);
        _kit.Power.Calls.Should().BeEmpty();
        _kit.Audio.Status.Should().Be(AudioCaptureStatus.Off);
    }

    [Theory]
    [InlineData("terminal.execute")]
    [InlineData("terminal.powershell")]
    [InlineData("terminal.runCommand")]
    [InlineData("terminal.whoAmI")]
    [InlineData("power.shutdown")]
    [InlineData("power.lock")]
    [InlineData("audio.start")]
    [InlineData("audio.stop")]
    [InlineData("added.later")]
    [InlineData("permissions.updateAll")]
    [InlineData("mouse")]
    public async Task A_command_that_is_not_listed_is_refused(string command)
    {
        await StartAsync();

        var answer = await RunAsync(command, new { command = Secret });

        answer.GetProperty("status").GetString().Should().Be("error");
        answer.GetProperty("error").ToString().Should().Contain("login screen");
        NothingRan();
        _kit.Log.Snapshot().Should().Contain(l => l.Contains(command) && l.Contains("refused"))
            .And.NotContain(l => l.Contains(Secret));
    }

    [Fact]
    public async Task A_refused_command_without_an_id_is_only_logged()
    {
        await StartAsync();

        await _server.CommandAsync("terminal.execute", new { command = Secret });
        await HostKit.UntilAsync(
            () => _kit.Log.Snapshot().Any(l => l.Contains("terminal.execute") && l.Contains("refused")), "refused");

        NothingRan();
        _kit.Log.Snapshot().Should().NotContain(l => l.Contains(Secret));
    }

    [Fact]
    public async Task Sound_is_reported_as_unavailable_and_never_starts()
    {
        await StartAsync();

        await _server.CommandAsync("audio.start");

        var status = await _server.ReceiveAsync(m =>
            m.TryGetProperty("command", out var command) && command.GetString() == "webrtc.audio_status");
        status.GetProperty("payload").GetProperty("state").GetString().Should().Be("unavailable");
        status.GetProperty("payload").GetProperty("reason").GetString().Should().Be("not_supported");
        NothingRan();
    }

    [Fact]
    public async Task Mouse_keyboard_and_video_commands_work()
    {
        await StartAsync();

        foreach (var (command, payload) in new (string, object)[]
                 {
                     ("mouse.down", new { button = 0 }),
                     ("mouse.up", new { button = 0 }),
                     ("keyboard.keyDown", new { key = 65 }),
                     ("keyboard.keyUp", new { key = 65 }),
                     ("webrtc.set_fps", new { fps = 20 }),
                     ("permissions.update", new { permissions = new { see_screen = true } }),
                 })
        {
            (await RunAsync(command, payload)).GetProperty("status").GetString().Should().Be("success", command);
        }

        _kit.Steps.All.Should().Equal("down 65", "up 65");
        _kit.Display.FakeMouse.MouseUpCalls.Should().Equal(0);
    }

    [Fact]
    public async Task A_removed_device_is_signed_out()
    {
        var reason = new TaskCompletionSource<SignedOutReason>();
        _kit.Host.SignedOut += r => reason.TrySetResult(r);
        await StartAsync();

        await _server.CommandAsync("device.deleted");

        (await reason.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(SignedOutReason.DeviceRemoved);
    }

    [Fact]
    public void Of_the_permissions_only_screen_mouse_and_keyboard_are_left()
    {
        var owner = PeerPermissions.OwnerEquivalent with { ViewerId = "owner", ExpiresIn = TimeSpan.FromHours(1) };

        HostMode.LoginScreen.Limit(owner).Should().Be(PeerPermissions.None with
        {
            SeeScreen = true, AccessMouse = true, AccessKeyboard = true,
            ViewerId = "owner", ExpiresIn = TimeSpan.FromHours(1),
        });
        HostMode.LoginScreen.Limit(PeerPermissions.None).Should().Be(PeerPermissions.None);
        HostMode.UserSession.Limit(owner).Should().BeSameAs(owner);
    }
}
