using Desktop.Platform;
using Desktop.Platform.Linux;
using Desktop.Platform.Linux.Helper;
using Desktop.Platform.Windows;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Interfaces;
using Desktop.Services.Video;
using Desktop.Tests.Commands.Fakes;
using Desktop.Tests.Services.Display;
using FluentAssertions;

namespace Desktop.Tests.Platform;

/// <summary>Which display backend each system and session gets.</summary>
public class DisplayBackendChoiceTests
{
    private static Func<string, string?> Env(string? type, string? display, string? wayland) => name => name switch
    {
        "XDG_SESSION_TYPE" => type,
        "DISPLAY" => display,
        "WAYLAND_DISPLAY" => wayland,
        _ => null,
    };

    [Theory]
    [InlineData("x11", ":0", null)]
    [InlineData("X11", ":0", null)]
    [InlineData("x11", ":0", "wayland-0")]
    [InlineData(null, ":0", null)]
    [InlineData("", ":0", "")]
    [InlineData("tty", ":0", null)]
    [InlineData("unspecified", ":0", null)]
    public void X11_sessions_get_the_x11_backend(string? type, string? display, string? wayland)
    {
        var providers = DisplayBackendCatalog.For(false, true, Env(type, display, wayland));

        var provider = providers.First();
        provider.Should().BeOfType<X11DisplayBackendProvider>();
        provider.CheckSession().Should().Be(CapabilityStatus.Available);
        providers.Skip(1).Should().OnlyContain(p => !p.CheckSession().IsAvailable);
    }

    [Theory]
    [InlineData("wayland", ":0", "wayland-0", null)]
    [InlineData(null, null, "wayland-0", null)]
    [InlineData("x11", ":0", null, "unsupported_session")]
    [InlineData("tty", null, null, "no_display")]
    public void Only_wayland_sessions_suit_the_helper(string? type, string? display, string? wayland, string? reason)
    {
        var provider = DisplayBackendCatalog.For(false, true, Env(type, display, wayland)).Last();

        provider.Should().BeOfType<HelperDisplayBackendProvider>();
        provider.CheckSession().WireReason.Should().Be(reason);
    }

    [Theory]
    [InlineData("wayland", ":0", "wayland-0", "unsupported_session")]
    [InlineData("wayland", ":0", null, "unsupported_session")]
    [InlineData("wayland", null, null, "unsupported_session")]
    [InlineData("Wayland", null, "wayland-0", "unsupported_session")]
    [InlineData(null, ":0", "wayland-0", "unsupported_session")]
    [InlineData(null, null, "wayland-0", "unsupported_session")]
    [InlineData("tty", ":0", "wayland-0", "unsupported_session")]
    [InlineData("x11", null, null, "no_display")]
    [InlineData("x11", "", null, "no_display")]
    [InlineData(null, null, null, "no_display")]
    [InlineData("tty", null, null, "no_display")]
    public void Other_linux_sessions_get_the_unavailable_backend_without_opening_x11(
        string? type, string? display, string? wayland, string reason)
    {
        var opened = 0;
        T Opened<T>(T part) { opened++; return part; }
        var provider = new X11DisplayBackendProvider(
            LinuxSession.Detect(Env(type, display, wayland)),
            _ => Opened(new FakeScreen()),
            _ => Opened(new FakeKeyboardService()),
            _ => Opened(new FakeMouseService()));

        var backend = DisplayBackendSelector.Select([provider], TestLog.Create());

        backend.Should().BeOfType<UnavailableDisplayBackend>();
        backend.ScreenStatus.WireReason.Should().Be(reason);
        backend.InputStatus.WireReason.Should().Be(reason);
        opened.Should().Be(0);
    }

    [Fact]
    public void X11_display_that_cannot_be_opened_gives_no_display()
    {
        static DisplayUnavailableException Closed() => new(UnavailableReason.NoDisplay, "cannot open");
        var provider = new X11DisplayBackendProvider(
            LinuxSessionKind.X11, _ => throw Closed(), _ => throw Closed(), _ => throw Closed());

        var backend = DisplayBackendSelector.Select([provider], TestLog.Create());

        backend.Should().BeOfType<UnavailableDisplayBackend>();
        backend.ScreenStatus.WireReason.Should().Be("no_display");
        backend.InputStatus.WireReason.Should().Be("no_display");
    }

    [Fact]
    public void X11_without_the_test_extension_keeps_the_screen_and_refuses_input()
    {
        // What LinuxKeyboardService does without the extension.
        var provider = new X11DisplayBackendProvider(
            LinuxSessionKind.X11,
            _ => new FakeScreen(),
            _ => throw new DisplayUnavailableException(UnavailableReason.Error, "no extension"),
            _ => new FakeMouseService());

        var backend = DisplayBackendSelector.Select([provider], TestLog.Create());

        backend.Name.Should().Be("x11");
        backend.ScreenStatus.IsAvailable.Should().BeTrue();
        backend.InputStatus.WireReason.Should().Be("error");
        backend.Invoking(b => b.Mouse.MoveTo(1, 1, null)).Should().Throw<DisplayUnavailableException>();
    }

    [Fact]
    public void Windows_gets_the_windows_backend()
    {
        var provider = DisplayBackendCatalog.For(true, false, _ => null).Should().ContainSingle().Subject;

        provider.Should().BeOfType<WindowsDisplayBackendProvider>();
        provider.CheckSession().Should().Be(CapabilityStatus.Available);
    }

    [Fact]
    public void Windows_screen_failure_leaves_input_available()
    {
        var provider = new WindowsDisplayBackendProvider(
            _ => throw new InvalidOperationException("no capture"),
            _ => new FakeKeyboardService(),
            _ => new FakeMouseService());

        var backend = DisplayBackendSelector.Select([provider], TestLog.Create());

        backend.Name.Should().Be("windows");
        backend.ScreenStatus.WireReason.Should().Be("error");
        backend.InputStatus.IsAvailable.Should().BeTrue();
    }

    [Theory]
    [InlineData("windows")]
    [InlineData("x11")]
    public void A_sleeping_monitor_is_noticed_through_the_provider(string name)
    {
        var power = new FakePower { IsAsleep = true };
        IDisplayBackendProvider provider = name == "windows"
            ? new WindowsDisplayBackendProvider(
                _ => new FakeScreen(), _ => new FakeKeyboardService(), _ => new FakeMouseService(), _ => power)
            : new X11DisplayBackendProvider(
                LinuxSessionKind.X11,
                _ => new FakeScreen(), _ => new FakeKeyboardService(), _ => new FakeMouseService(), _ => power);

        using var backend = provider.Open(TestLog.Create());

        backend.Screen!.Capture().Outcome.Should().Be(ScreenCaptureOutcome.Lost);
    }

    [Fact]
    public void Unknown_system_has_no_candidates()
    {
        DisplayBackendCatalog.For(false, false, _ => null).Should().BeEmpty();
    }
}
