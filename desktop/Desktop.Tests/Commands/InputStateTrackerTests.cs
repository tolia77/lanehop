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
        _tracker.KeyDown(16, _keyboard, InputSource.Relayed);
        _tracker.MouseDown(1, _mouse, InputSource.Relayed);

        _tracker.ReleaseAll(_keyboard, _mouse);
        _tracker.ReleaseAll(_keyboard, _mouse);

        _keyboard.KeyUpCalls.Should().Equal(16);
        _mouse.MouseUpCalls.Should().Equal(1);
    }

    [Fact]
    public void A_refused_press_does_not_count_as_held()
    {
        var refusing = new UnavailableDisplayBackend(UnavailableReason.NoDisplay);
        _tracker.Invoking(t => t.KeyDown(16, refusing.Keyboard, InputSource.Relayed)).Should().Throw<DisplayUnavailableException>();
        _tracker.Invoking(t => t.MouseDown(1, refusing.Mouse, InputSource.Relayed)).Should().Throw<DisplayUnavailableException>();

        _tracker.ReleaseAll(_keyboard, _mouse);

        _keyboard.KeyUpCalls.Should().BeEmpty();
        _mouse.MouseUpCalls.Should().BeEmpty();
    }

    private static InputSource Direct(Func<bool>? permitted = null) => new(_ => permitted?.Invoke() ?? true, _ => { });

    [Fact]
    public void Ending_one_source_releases_only_what_it_holds_alone()
    {
        var direct = Direct();
        _tracker.KeyDown(17, _keyboard, direct);
        _tracker.KeyDown(65, _keyboard, direct);
        _tracker.KeyDown(16, _keyboard, InputSource.Relayed);
        _tracker.KeyDown(65, _keyboard, InputSource.Relayed);
        _tracker.MouseDown(0, _mouse, direct);

        _tracker.Release(direct, _keyboard, _mouse);
        _tracker.Release(direct, _keyboard, _mouse);

        _keyboard.KeyUpCalls.Should().Equal(17);
        _mouse.MouseUpCalls.Should().Equal(0);
        _tracker.ReleaseAll(_keyboard, _mouse);
        _keyboard.KeyUpCalls.Should().BeEquivalentTo(new ushort[] { 17, 16, 65 });
    }

    [Fact]
    public void A_key_let_go_through_another_source_is_not_released_again()
    {
        var direct = Direct();
        _tracker.KeyDown(16, _keyboard, direct);
        _tracker.KeyUp(16, _keyboard, InputSource.Relayed);

        _tracker.Release(direct, _keyboard, _mouse);

        _keyboard.KeyUpCalls.Should().Equal(16);
    }

    [Fact]
    public void Nothing_is_pressed_or_let_go_by_a_source_that_ended_or_may_not()
    {
        var ended = Direct();
        ended.End();
        foreach (var source in new[] { ended, Direct(() => false) })
        {
            _tracker.Invoking(t => t.KeyDown(16, _keyboard, source)).Should().Throw<InputRefusedException>();
            _tracker.Invoking(t => t.KeyUp(16, _keyboard, source)).Should().Throw<InputRefusedException>();
            _tracker.Invoking(t => t.MouseDown(0, _mouse, source)).Should().Throw<InputRefusedException>();
            _tracker.Invoking(t => t.MouseUp(0, _mouse, source)).Should().Throw<InputRefusedException>();
        }

        _tracker.ReleaseAll(_keyboard, _mouse);
        _keyboard.KeyDownCalls.Should().BeEmpty();
        _keyboard.KeyUpCalls.Should().BeEmpty();
        _mouse.MouseDownCalls.Should().BeEmpty();
        _mouse.MouseUpCalls.Should().BeEmpty();
    }
}
