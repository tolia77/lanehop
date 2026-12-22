using Desktop.Services.Display;
using Desktop.Services.Interfaces;
using Desktop.Tests.Commands.Fakes;
using FluentAssertions;

namespace Desktop.Tests.Services.Display;

public class DisplayBackendTests
{
    private static readonly DisplayUnavailableException NoDisplay =
        new(DisplayUnavailableReason.NoDisplay, "cannot open");

    [Fact]
    public void Every_part_open_is_available()
    {
        var screen = new FakeScreen();
        var keyboard = new FakeKeyboardService();
        var mouse = new FakeMouseService();

        var backend = DisplayBackend.Open("test", TestLog.Create(), () => screen, () => keyboard, () => mouse);

        backend.ScreenStatus.Should().Be(DisplayPartStatus.Available);
        backend.InputStatus.Should().Be(DisplayPartStatus.Available);
        backend.Screen.Should().BeSameAs(screen);
        backend.Keyboard.Should().BeSameAs(keyboard);
        backend.Mouse.Should().BeSameAs(mouse);
    }

    [Fact]
    public void Screen_failure_leaves_input_available()
    {
        var backend = DisplayBackend.Open("test", TestLog.Create(),
            () => throw new InvalidOperationException("boom"), () => new FakeKeyboardService(), () => new FakeMouseService());

        backend.Screen.Should().BeNull();
        backend.ScreenStatus.Should().Be(DisplayPartStatus.Unavailable(DisplayUnavailableReason.Error));
        backend.InputStatus.IsAvailable.Should().BeTrue();
    }

    [Fact]
    public void Mouse_failure_disposes_the_keyboard_and_refuses_both()
    {
        var keyboard = new DisposableKeyboard();

        var backend = DisplayBackend.Open("test", TestLog.Create(),
            () => new FakeScreen(), () => keyboard, () => throw NoDisplay);

        backend.ScreenStatus.IsAvailable.Should().BeTrue();
        backend.InputStatus.Should().Be(DisplayPartStatus.Unavailable(DisplayUnavailableReason.NoDisplay));
        keyboard.Disposed.Should().BeTrue();
        AssertRefuses(backend, DisplayUnavailableReason.NoDisplay);
    }

    [Fact]
    public void Dispose_releases_the_parts()
    {
        var screen = new FakeScreen();
        var keyboard = new DisposableKeyboard();

        DisplayBackend.Open("test", TestLog.Create(), () => screen, () => keyboard, () => new FakeMouseService()).Dispose();

        screen.Disposed.Should().BeTrue();
        keyboard.Disposed.Should().BeTrue();
    }

    [Fact]
    public void Unavailable_backend_has_no_screen_and_refuses_all_input()
    {
        var backend = new UnavailableDisplayBackend(DisplayUnavailableReason.UnsupportedSession);

        backend.Screen.Should().BeNull();
        backend.ScreenStatus.WireReason.Should().Be("unsupported_session");
        backend.InputStatus.WireReason.Should().Be("unsupported_session");
        AssertRefuses(backend, DisplayUnavailableReason.UnsupportedSession);
    }

    [Theory]
    [InlineData(DisplayUnavailableReason.UnsupportedSession, "unsupported_session")]
    [InlineData(DisplayUnavailableReason.NoDisplay, "no_display")]
    [InlineData(DisplayUnavailableReason.Error, "error")]
    [InlineData(DisplayUnavailableReason.None, "error")]
    public void Unavailable_status_always_has_a_wire_reason(DisplayUnavailableReason reason, string expected)
    {
        DisplayPartStatus.Unavailable(reason).WireReason.Should().Be(expected);
        DisplayPartStatus.Available.WireReason.Should().BeNull();
    }

    private static void AssertRefuses(IDisplayBackend backend, DisplayUnavailableReason reason)
    {
        IKeyboardService keyboard = backend.Keyboard;
        IMouseService mouse = backend.Mouse;
        Action[] calls =
        [
            () => keyboard.KeyDown(65), () => keyboard.KeyUp(65), () => keyboard.Press(65), () => keyboard.TypeText("a"),
            () => mouse.MoveTo(1, 1), () => mouse.MouseDown(0), () => mouse.MouseUp(0),
            () => mouse.Scroll(1), () => mouse.Click(), () => mouse.DoubleClick(),
        ];

        foreach (var call in calls)
            call.Should().Throw<DisplayUnavailableException>().Which.Reason.Should().Be(reason);
        keyboard.IsXtestAvailable.Should().BeFalse();
    }
}
