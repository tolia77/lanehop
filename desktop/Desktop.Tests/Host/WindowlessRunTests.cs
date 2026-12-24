using Desktop.Host;
using Desktop.Services.Interfaces;
using FluentAssertions;

namespace Desktop.Tests.Host;

/// <summary>A start with <c>--no-window</c>: when it ends, and with which exit code.</summary>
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
        WindowlessRun.RunAsync(kit.Host, _instance, kit.Log, _stop.Task).WaitAsync(TimeSpan.FromSeconds(20));

    private static void ShouldBeReleased(HostKit kit)
    {
        kit.Steps.All.Should().Contain("display");
        kit.Clipboard.Disposed.Should().BeTrue();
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
