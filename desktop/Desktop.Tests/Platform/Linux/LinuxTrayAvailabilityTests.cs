using System.ComponentModel;
using Desktop.Platform.Linux;
using Desktop.Tests.Services.Display;
using FluentAssertions;

namespace Desktop.Tests.Platform.Linux;

public class LinuxTrayAvailabilityTests
{
    private int _probes;

    private Task<bool> WaitAsync(Func<int, bool> probe) => new LinuxTrayAvailability(
        TestLog.Create(), () => Task.FromResult(probe(++_probes)), TimeSpan.Zero).WaitForTrayAsync();

    [Fact]
    public async Task A_tray_that_is_there_is_found_at_once()
    {
        (await WaitAsync(_ => true)).Should().BeTrue();
        _probes.Should().Be(1);
    }

    [Fact]
    public async Task A_tray_that_appears_later_is_found() =>
        (await WaitAsync(probe => probe == 5)).Should().BeTrue();

    [Fact]
    public async Task Without_a_tray_it_gives_up()
    {
        (await WaitAsync(_ => false)).Should().BeFalse();
        _probes.Should().Be(11);
    }

    [Fact]
    public async Task One_failed_look_does_not_end_the_search()
    {
        (await WaitAsync(probe => probe == 1 ? throw new OperationCanceledException("busy") : probe == 3))
            .Should().BeTrue();
        _probes.Should().Be(3);
    }

    [Fact]
    public async Task When_every_look_fails_it_gives_up()
    {
        (await WaitAsync(_ => throw new InvalidOperationException("busctl exited with 1"))).Should().BeFalse();
        _probes.Should().Be(11);
    }

    [Fact]
    public async Task Without_the_lookup_tool_it_looks_only_once()
    {
        (await WaitAsync(_ => throw new Win32Exception(2))).Should().BeFalse();
        _probes.Should().Be(1);
    }
}
