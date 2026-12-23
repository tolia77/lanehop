using Desktop.Platform.Linux;
using Desktop.Tests.Services.Display;
using FluentAssertions;

namespace Desktop.Tests.Platform.Linux;

/// <summary>Real lock file and socket; every instance here stands for one launched copy.</summary>
public sealed class LinuxSingleInstanceTests : IDisposable
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(5);

    private readonly string _dir = Directory.CreateTempSubdirectory("one-").FullName;
    private readonly List<LinuxSingleInstance> _copies = [];
    private readonly SemaphoreSlim _requests = new(0);

    public void Dispose()
    {
        _copies.ForEach(c => c.Dispose());
        Directory.Delete(_dir, recursive: true);
    }

    private LinuxSingleInstance Launch(string? directory = null)
    {
        var copy = new LinuxSingleInstance(TestLog.Create(), directory ?? _dir);
        _copies.Add(copy);
        return copy;
    }

    [Fact]
    public void Only_the_first_copy_gets_the_claim()
    {
        Launch().TryClaim().Should().BeTrue();
        Launch().TryClaim().Should().BeFalse();
    }

    [Fact]
    public void Another_user_has_a_claim_of_their_own()
    {
        Launch().TryClaim().Should().BeTrue();
        Launch(Path.Combine(_dir, "other")).TryClaim().Should().BeTrue();
    }

    [Fact]
    public async Task Each_request_reaches_the_running_copy()
    {
        var running = Launch();
        running.TryClaim();
        running.OnActivationRequested(() => _requests.Release());

        for (var i = 0; i < 2; i++)
        {
            var second = Launch();
            second.TryClaim();
            second.ActivateRunningCopy();
            (await _requests.WaitAsync(Soon)).Should().BeTrue();
        }
    }

    [Fact]
    public async Task A_request_during_start_up_is_kept()
    {
        var running = Launch();
        running.TryClaim();

        Launch().ActivateRunningCopy();
        running.OnActivationRequested(() => _requests.Release());

        (await _requests.WaitAsync(Soon)).Should().BeTrue();
    }

    [Fact]
    public async Task A_callback_that_throws_does_not_stop_later_requests()
    {
        var running = Launch();
        running.TryClaim();
        running.OnActivationRequested(() =>
        {
            _requests.Release();
            throw new InvalidOperationException("broken");
        });

        Launch().ActivateRunningCopy();
        (await _requests.WaitAsync(Soon)).Should().BeTrue();
        Launch().ActivateRunningCopy();
        (await _requests.WaitAsync(Soon)).Should().BeTrue();
    }

    [Fact]
    public async Task The_app_can_start_again_after_it_quit()
    {
        var first = Launch();
        first.TryClaim();
        first.Dispose();

        var next = Launch();
        next.TryClaim().Should().BeTrue();
        next.OnActivationRequested(() => _requests.Release());
        Launch().ActivateRunningCopy();
        (await _requests.WaitAsync(Soon)).Should().BeTrue();
    }

    [Fact]
    public async Task Files_left_by_a_crash_do_not_block_a_start()
    {
        File.WriteAllText(Path.Combine(_dir, "instance.lock"), "");
        File.WriteAllText(Path.Combine(_dir, "instance.sock"), "");

        var next = Launch();
        next.TryClaim().Should().BeTrue();
        next.OnActivationRequested(() => _requests.Release());
        Launch().ActivateRunningCopy();
        (await _requests.WaitAsync(Soon)).Should().BeTrue();
    }

    [Fact]
    public void The_app_still_starts_when_the_claim_cannot_be_made()
    {
        var file = Path.Combine(_dir, "file");
        File.WriteAllText(file, "");

        Launch(Path.Combine(file, "below")).TryClaim().Should().BeTrue();
    }

    [Fact]
    public void Asking_when_nothing_runs_returns() =>
        Launch().Invoking(c => c.ActivateRunningCopy()).Should().NotThrow();

    [Theory]
    [InlineData("/run/user/1000", null, "/run/user/1000/lanehop")]
    [InlineData(null, null, "/home/me/.local/share/lanehop")]
    [InlineData("", "/data", "/data/lanehop")]
    public void Its_files_are_in_a_directory_of_the_user(string? runtimeDir, string? dataHome, string expected) =>
        LinuxSingleInstance.DirectoryFor(
            name => name == "XDG_RUNTIME_DIR" ? runtimeDir : name == "XDG_DATA_HOME" ? dataHome : null,
            "/home/me").Should().Be(expected);
}
