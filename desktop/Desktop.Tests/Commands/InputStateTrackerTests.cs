using Desktop.Models;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Tests.Commands.Fakes;
using Desktop.Tests.Services.Display;
using FluentAssertions;

namespace Desktop.Tests.Commands;

public class InputStateTrackerTests
{
    private readonly InputStateTracker _tracker = new(TestLog.Create());
    private readonly FakeKeyboardService _keyboard = new();
    private readonly FakeMouseService _mouse = new();

    [Fact]
    public void Held_keys_and_buttons_are_released_once()
    {
        _tracker.KeyDown(16, _keyboard);
        _tracker.MouseDown(1, _mouse);

        _tracker.ReleaseAll(_keyboard, _mouse);
        _tracker.ReleaseAll(_keyboard, _mouse);

        _keyboard.KeyUpCalls.Should().Equal(16);
        _mouse.MouseUpCalls.Should().Equal(1);
    }

    [Fact]
    public void A_refused_press_does_not_count_as_held()
    {
        var refusing = new UnavailableDisplayBackend(UnavailableReason.NoDisplay);
        _tracker.Invoking(t => t.KeyDown(16, refusing.Keyboard)).Should().Throw<DisplayUnavailableException>();
        _tracker.Invoking(t => t.MouseDown(1, refusing.Mouse)).Should().Throw<DisplayUnavailableException>();

        _tracker.ReleaseAll(_keyboard, _mouse);

        _keyboard.KeyUpCalls.Should().BeEmpty();
        _mouse.MouseUpCalls.Should().BeEmpty();
    }
}
