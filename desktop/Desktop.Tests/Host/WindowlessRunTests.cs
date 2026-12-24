using Desktop.Host;
using Desktop.Services.Interfaces;
using FluentAssertions;

namespace Desktop.Tests.Host;

/// <summary>A start without a window: in which mode, when it ends, and with which exit code.</summary>
public sealed class WindowlessRunTests
{
    private sealed class Instance : ISingleInstance
    {
        public Action? AskForWindow { get; private set; }
        public bool TryClaim() => true;
        public void ActivateRunningCopy() { }
        public void OnActivationRequested(Action callback) => AskForWindow = callback;
        public void Dispose() { }
    }

    private readonly Instance _instance = new();
    private readonly TaskCompletionSource _stop = new();

    private Task<int> RunAsync(HostKit kit) =>
        WindowlessRun.RunAsync(kit.Host, _instance, kit.Log, _stop.Task, HostMode.UserSession).WaitAsync(TimeSpan.FromSeconds(20));

    private static void ShouldBeReleased(HostKit kit)
    {
        kit.Steps.All.Should().Contain("display");
        kit.Clipboard.Disposed.Should().BeTrue();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, false, "--minimized")]
    [InlineData(true, false, "--no-window")]
    [InlineData(true, true, "--login-screen")]
    [InlineData(true, true, "--no-window", "--login-screen")]
    public void The_arguments_decide_about_the_window_and_the_mode(bool windowless, bool loginScreen, params string[] args)
    {
        WindowlessRun.IsRequested(args).Should().Be(windowless);
        WindowlessRun.ModeFor(args).Should().BeSameAs(loginScreen ? HostMode.LoginScreen : HostMode.UserSession);
    }

    [Fact]
    public async Task The_mode_is_logged()
    {
        using var kit = new HostKit("ws://127.0.0.1:1/cable", signedIn: false);

        await WindowlessRun.RunAsync(kit.Host, _instance, kit.Log, _stop.Task, HostMode.LoginScreen);

        kit.Log.Snapshot().Should().Contain(l => l.Contains("without a window") && l.Contains("login screen mode"));
    }

    [Fact]
    public async Task Nobody_signed_in_ends_with_an_error()
    {
        using var kit = new HostKit("ws://127.0.0.1:1/cable", signedIn: false);

        (await RunAsync(kit)).Should().NotBe(0);

        kit.Log.Snapshot().Should().Contain(l => l.Contains("nobody is signed in"));
        ShouldBeReleased(kit);
    }

    [Fact]
    public async Task A_removed_device_ends_with_an_error()
    {
        using var server = new CableServer();
        using var kit = new HostKit(server.CableUrl);
        var run = RunAsync(kit);
        await kit.ConnectedAsync();

        await server.CommandAsync("device.deleted");

        (await run).Should().NotBe(0);
        kit.Log.Snapshot().Should().Contain(l => l.Contains("Exiting") && l.Contains("removed"));
        kit.Tokens.SignedIn.Should().BeFalse();
        ShouldBeReleased(kit);
    }

    [Fact]
    public async Task A_refused_sign_in_ends_with_an_error()
    {
        using var server = new CableServer { RejectsSignIn = true };
        using var kit = new HostKit(server.CableUrl);

        (await RunAsync(kit)).Should().NotBe(0);

        kit.Log.Snapshot().Should().Contain(l => l.Contains("Exiting") && l.Contains("no longer accepted"));
        ShouldBeReleased(kit);
    }

    [Fact]
    public async Task Being_asked_to_stop_releases_everything_and_is_no_error()
    {
        using var server = new CableServer();
        using var kit = new HostKit(server.CableUrl);
        var run = RunAsync(kit);
        await kit.ConnectedAsync();

        _stop.SetResult();

        (await run).Should().Be(0);
        ShouldBeReleased(kit);
        kit.Tokens.SignedIn.Should().BeTrue();
    }

    [Fact]
    public async Task Another_launch_is_logged_and_changes_nothing()
    {
        using var server = new CableServer();
        using var kit = new HostKit(server.CableUrl);
        var run = RunAsync(kit);
        await kit.ConnectedAsync();

        _instance.AskForWindow!();

        kit.Log.Snapshot().Should().Contain(l => l.Contains("Another launch"));
        run.IsCompleted.Should().BeFalse();
        server.Live.Should().Be(1);
        _stop.SetResult();
        await run;
    }
}
