using System.Diagnostics;
using Desktop.Platform.Linux.Helper;
using Desktop.Services.Display;
using Desktop.Tests.Services.Display;
using FluentAssertions;
using HelperProtocol;
using ScreenHelper;

namespace Desktop.Tests.Platform.Linux.Helper;

/// <summary>Which monitors there are, and where the shown one lies.</summary>
public class MonitorsTests
{
    [Fact]
    public void The_shown_monitor_is_found_by_name_in_the_box_around_all()
    {
        (string, MonitorArea)[] monitors =
        [
            ("eDP-1", new(0, 200, 1920, 1080)), ("HDMI-A-1", new(1920, 0, 2560, 1440)), ("off", new(9000, 0, 0, 0)),
        ];

        DesktopMonitors.Find("HDMI-A-1", monitors).Should().Be(
            new MonitorPlace(new MonitorArea(1920, 0, 2560, 1440), new MonitorArea(0, 0, 4480, 1440)));
        DesktopMonitors.Find("DP-1", monitors).Should().BeNull();
        DesktopMonitors.Find("off", monitors).Should().BeNull();
        DesktopMonitors.Find("eDP-1", []).Should().BeNull();
    }

    [Fact]
    public void A_lookup_that_hangs_holds_up_nobody_and_is_not_started_twice()
    {
        using var answers = new ManualResetEventSlim();
        int started = 0;
        var monitors = new DesktopMonitors(TestLog.Create(), () =>
        {
            Interlocked.Increment(ref started);
            answers.Wait();
            return [("eDP-1", new MonitorArea(0, 0, 1920, 1080))];
        });
        try
        {
            var waited = Stopwatch.StartNew();
            for (int i = 0; i < 20; i++) monitors.Find("eDP-1").Should().BeNull();
            waited.ElapsedMilliseconds.Should().BeLessThan(DesktopMonitors.WaitMs + 500, "only the first one waits");
            started.Should().Be(1);
        }
        finally
        {
            answers.Set();
        }

        SpinWait.SpinUntil(() => monitors.Find("eDP-1") != null, 5000).Should().BeTrue();
    }

    [Fact]
    public void While_a_lookup_hangs_the_last_known_list_is_used()
    {
        using var answers = new ManualResetEventSlim(true);
        int started = 0;
        var monitors = new DesktopMonitors(TestLog.Create(), () =>
        {
            Interlocked.Increment(ref started);
            answers.Wait();
            return [("eDP-1", new MonitorArea(0, 0, 1920, 1080))];
        });
        SpinWait.SpinUntil(() => monitors.Find("eDP-1") != null, 5000).Should().BeTrue();
        answers.Reset();
        try
        {
            SpinWait.SpinUntil(() =>
            {
                monitors.Find("eDP-1").Should().NotBeNull();
                return Volatile.Read(ref started) == 2;
            }, 5000).Should().BeTrue("the list is read again after a while");
            monitors.Find("eDP-1").Should().NotBeNull();
        }
        finally
        {
            answers.Set();
        }
    }

    [Theory]
    [InlineData(14, 1, "eDP-1")]
    [InlineData(11, 2, "HDMI-A-2")]
    [InlineData(10, 3, "DP-3")]
    [InlineData(99, 1, "Unknown-1")]
    public void Connectors_have_the_names_that_desktops_use(uint type, uint number, string name) =>
        Monitors.Name(type, number).Should().Be(name);

    [Fact]
    public void Enabled_connectors_of_all_cards_are_counted()
    {
        string root = Directory.CreateTempSubdirectory("desktop-tests-").FullName;
        try
        {
            foreach (var (name, state) in new[]
                { ("card0-eDP-1", "enabled\n"), ("card0-DP-1", "disabled\n"), ("card1-HDMI-A-1", "enabled\n") })
            {
                Directory.CreateDirectory(Path.Combine(root, name));
                File.WriteAllText(Path.Combine(root, name, "enabled"), state);
            }
            Directory.CreateDirectory(Path.Combine(root, "card0"));
            Directory.CreateDirectory(Path.Combine(root, "card1-DP-9")); // unplugged while it is read

            Monitors.Count(root).Should().Be(2);
            Monitors.Count(Path.Combine(root, "none")).Should().Be(0);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("enabled", "On", ReplyStatus.Unreadable)]
    [InlineData("enabled", "Off", ReplyStatus.NoPicture)] // blanked
    [InlineData("disabled", "On", ReplyStatus.NoPicture)]
    [InlineData("enabled", null, ReplyStatus.NoPicture)] // unplugged while it is read
    public void A_monitor_that_is_on_at_a_card_that_cannot_be_opened_is_unreadable(
        string enabled, string? power, ReplyStatus answer)
    {
        string root = Directory.CreateTempSubdirectory("desktop-tests-").FullName;
        try
        {
            foreach (var (name, on, dpms) in new[] { ("card0-HDMI-A-1", enabled, power), ("card1-eDP-1", "enabled", "On") })
            {
                Directory.CreateDirectory(Path.Combine(root, name));
                File.WriteAllText(Path.Combine(root, name, "enabled"), on + "\n");
                if (dpms != null) File.WriteAllText(Path.Combine(root, name, "dpms"), dpms + "\n");
            }

            CardPictureSource.WithoutPicture(1, new HashSet<string> { "card0" }, root).Should().Be(answer);
            CardPictureSource.WithoutPicture(1, new HashSet<string>(), root).Should().Be(ReplyStatus.NoPicture);
            CardPictureSource.WithoutPicture(0, new HashSet<string>(), root).Should().Be(ReplyStatus.Unreadable);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
