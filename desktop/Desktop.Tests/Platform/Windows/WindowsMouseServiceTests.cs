using System.Runtime.Versioning;
using Desktop.Platform.Windows;
using Desktop.Services.Display;
using Desktop.Tests.Services.Display;
using FluentAssertions;

namespace Desktop.Tests.Platform.Windows;

/// <summary>Runs on every system: the calls into Windows are replaced.</summary>
[SupportedOSPlatform("windows")]
public class WindowsMouseServiceTests
{
    private readonly List<string> _calls = new();
    private MonitorArea? _monitor = new(0, 0, 1920, 1080);
    private readonly WindowsMouseService _mouse;

    public WindowsMouseServiceTests() => _mouse = new WindowsMouseService(
        TestLog.Create(),
        () => _monitor,
        (x, y) => { _calls.Add($"cursor {x},{y}"); return true; },
        (flags, dx, dy, data, _) => _calls.Add($"event {flags:X} {dx},{dy},{data}"));

    [Fact]
    public void A_move_places_the_cursor_and_then_counts_as_input()
    {
        _mouse.MoveTo(10, 20, null);

        _calls.Should().Equal("cursor 10,20", $"event {WindowsMouseService.MOUSEEVENTF_MOVE:X} 0,0,0");
    }

    [Fact]
    public void A_move_without_a_monitor_is_refused_but_still_wakes_it()
    {
        _monitor = null;

        _mouse.Invoking(m => m.MoveTo(10, 20, null)).Should().Throw<DisplayUnavailableException>();

        _calls.Should().Equal($"event {WindowsMouseService.MOUSEEVENTF_MOVE:X} 0,0,0");
    }
}
