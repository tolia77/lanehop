using Desktop.Platform;
using Desktop.Services.Clipboard;
using Desktop.Services.Clipboard.Platforms;
using Desktop.Tests.Services.Display;
using FluentAssertions;

namespace Desktop.Tests.Platform;

/// <summary>Which clipboard watcher each system and session gets.</summary>
public class ClipboardChoiceTests
{
    private static ISystemClipboard Choose(
        bool isWindows, bool isLinux, string? type = null, string? display = null, string? wayland = null) =>
        ClipboardCatalog.For(isWindows, isLinux, name => name switch
        {
            "XDG_SESSION_TYPE" => type,
            "DISPLAY" => display,
            "WAYLAND_DISPLAY" => wayland,
            _ => null,
        }, TestLog.Create());

    [Fact]
    public void Windows_gets_the_windows_watcher() =>
        Choose(true, false).GetType().Name.Should().Be(nameof(WindowsClipboard));

    [Theory]
    [InlineData("x11", null)]
    [InlineData("x11", "wayland-0")]
    [InlineData(null, null)]
    public void X11_sessions_get_the_x11_watcher(string? type, string? wayland) =>
        Choose(false, true, type, ":0", wayland).GetType().Name.Should().Be(nameof(X11Clipboard));

    // The X11 watcher is the only class that opens X11, so not choosing it means X11 stays closed.
    [Theory]
    [InlineData("wayland", ":0", "wayland-0")]
    [InlineData("wayland", ":0", null)]
    [InlineData(null, ":0", "wayland-0")]
    [InlineData("tty", ":0", "wayland-0")]
    public void Wayland_sessions_get_the_wayland_watcher(string? type, string? display, string? wayland) =>
        Choose(false, true, type, display, wayland).GetType().Name.Should().Be(nameof(WaylandClipboard));

    [Theory]
    [InlineData("x11", null, null, "no_display")]
    [InlineData(null, null, null, "no_display")]
    public void Other_linux_sessions_are_unavailable_with_a_reason(
        string? type, string? display, string? wayland, string reason)
    {
        var watcher = Choose(false, true, type, display, wayland);

        watcher.Should().BeOfType<UnavailableClipboard>();
        watcher.Start();
        watcher.Status.WireReason.Should().Be(reason);
    }

    [Fact]
    public void Unknown_system_is_unavailable() =>
        Choose(false, false).Status.WireReason.Should().Be("unsupported_session");
}
