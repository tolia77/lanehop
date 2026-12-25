using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Interfaces;
using Desktop.Services.Video;
using Desktop.Tests.Commands.Fakes;
using FluentAssertions;

namespace Desktop.Tests.Services.Display;

public class DisplayBackendTests
{
    private static readonly DisplayUnavailableException NoDisplay =
        new(UnavailableReason.NoDisplay, "cannot open");

    [Fact]
    public void Every_part_open_is_available()
    {
        var screen = new FakeScreen();
        var keyboard = new FakeKeyboardService();
        var mouse = new FakeMouseService();

        var backend = DisplayBackend.Open("test", TestLog.Create(), () => screen, () => keyboard, () => mouse);

        backend.ScreenStatus.Should().Be(CapabilityStatus.Available);
        backend.InputStatus.Should().Be(CapabilityStatus.Available);
        backend.Screen!.Capture().Outcome.Should().Be(ScreenCaptureOutcome.Unchanged, "it is the opened screen that answers");
        backend.Keyboard.Should().BeSameAs(keyboard);
        backend.Mouse.Should().BeSameAs(mouse);
    }

    [Fact]
    public void Screen_failure_leaves_input_available()
    {
        var backend = DisplayBackend.Open("test", TestLog.Create(),
            () => throw new InvalidOperationException("boom"), () => new FakeKeyboardService(), () => new FakeMouseService());

        backend.Screen.Should().BeNull();
        backend.ScreenStatus.Should().Be(CapabilityStatus.Unavailable(UnavailableReason.Error));
        backend.InputStatus.IsAvailable.Should().BeTrue();
    }

    [Fact]
    public void Mouse_failure_disposes_the_keyboard_and_refuses_both()
    {
        var keyboard = new DisposableKeyboard();

        var backend = DisplayBackend.Open("test", TestLog.Create(),
            () => new FakeScreen(), () => keyboard, () => throw NoDisplay);

        backend.ScreenStatus.IsAvailable.Should().BeTrue();
        backend.InputStatus.Should().Be(CapabilityStatus.Unavailable(UnavailableReason.NoDisplay));
        keyboard.Disposed.Should().BeTrue();
        AssertRefuses(backend, UnavailableReason.NoDisplay);
    }

    [Fact]
    public void Dispose_releases_the_parts()
    {
        var screen = new FakeScreen();
        var keyboard = new DisposableKeyboard();
        var power = new FakePower();

        DisplayBackend.Open("test", TestLog.Create(),
            () => screen, () => keyboard, () => new FakeMouseService(), () => power).Dispose();

        screen.Disposed.Should().BeTrue();
        power.Disposed.Should().BeTrue();
        keyboard.Disposed.Should().BeTrue();
    }

    [Fact]
    public void An_unknown_power_state_leaves_the_screen_working()
    {
        long now = 0;
        var log = TestLog.Create();
        var backend = DisplayBackend.Open("test", log,
            () => new FakeScreen(), () => new FakeKeyboardService(), () => new FakeMouseService(),
            () => throw new InvalidOperationException("no power state"), () => now);

        for (; now <= 5000; now += 100)
            backend.Screen!.Capture().Outcome.Should().Be(ScreenCaptureOutcome.Unchanged);

        backend.ScreenStatus.IsAvailable.Should().BeTrue();
        log.Snapshot().Should().ContainSingle(l => l.Contains("no power state"));
    }

    [Fact]
    public void A_lost_picture_changes_the_screen_only()
    {
        long now = 0;
        var backend = DisplayBackend.Open("test", TestLog.Create(),
            () => new FakeScreen(), () => new FakeKeyboardService(), () => new FakeMouseService(),
            () => new FakePower { IsAsleep = true }, () => now);
        var screen = backend.Screen;
        int changes = 0;
        backend.StatusChanged += () => changes++;

        for (; now <= 3000; now += 100) screen!.Capture();

        changes.Should().Be(1);
        backend.ScreenStatus.WireReason.Should().Be("no_picture");
        backend.InputStatus.IsAvailable.Should().BeTrue();
        backend.Screen.Should().BeSameAs(screen);
    }

    [Fact]
    public void Unavailable_backend_has_no_screen_and_refuses_all_input()
    {
        var backend = new UnavailableDisplayBackend(UnavailableReason.UnsupportedSession);

        backend.Screen.Should().BeNull();
        backend.ScreenStatus.WireReason.Should().Be("unsupported_session");
        backend.InputStatus.WireReason.Should().Be("unsupported_session");
        AssertRefuses(backend, UnavailableReason.UnsupportedSession);
    }

    [Theory]
    [InlineData(UnavailableReason.UnsupportedSession, "unsupported_session")]
    [InlineData(UnavailableReason.NoDisplay, "no_display")]
    [InlineData(UnavailableReason.NoPicture, "no_picture")]
    [InlineData(UnavailableReason.HelperMissing, "helper_missing")]
    [InlineData(UnavailableReason.GpuUnsupported, "gpu_unsupported")]
    [InlineData(UnavailableReason.PermissionRequired, "permission_required")]
    [InlineData(UnavailableReason.Error, "error")]
    [InlineData(UnavailableReason.None, "error")]
    public void Unavailable_status_always_has_a_wire_reason(UnavailableReason reason, string expected)
    {
        CapabilityStatus.Unavailable(reason).WireReason.Should().Be(expected);
        CapabilityStatus.Available.WireReason.Should().BeNull();
    }

    private static void AssertRefuses(IDisplayBackend backend, UnavailableReason reason)
    {
        IKeyboardService keyboard = backend.Keyboard;
        IMouseService mouse = backend.Mouse;
        Action[] calls =
        [
            () => keyboard.KeyDown(65), () => keyboard.KeyUp(65), () => keyboard.Press(65), () => keyboard.TypeText("a"),
            () => mouse.MoveTo(1, 1, null), () => mouse.MouseDown(0), () => mouse.MouseUp(0),
            () => mouse.Scroll(1), () => mouse.Click(), () => mouse.DoubleClick(),
        ];

        foreach (var call in calls)
            call.Should().Throw<DisplayUnavailableException>().Which.Reason.Should().Be(reason);
    }
}
