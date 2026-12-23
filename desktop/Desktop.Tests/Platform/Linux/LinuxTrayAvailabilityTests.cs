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
    public async Task A_failed_look_counts_as_no_tray()
    {
        (await WaitAsync(_ => throw new InvalidOperationException("no busctl"))).Should().BeFalse();
        _probes.Should().Be(1);
    }
}
