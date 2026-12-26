using System.Diagnostics;
using Desktop.Platform.Linux;
using Desktop.Services;
using Desktop.Services.Display;
using FluentAssertions;

namespace Desktop.Tests.Platform.Linux;

/// <summary>Typing on a desktop without KWin's request, through a made-up input method service.</summary>
public sealed class InputMethodTypistTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("desktop-tests-").FullName;
    private readonly FakeDesktop _desktop;
    private readonly FakeInputMethods _service;
    private readonly DesktopTypist _typist;
    private string? _address;
    private int _taps;
    private Action? _onTap;

    public InputMethodTypistTests()
    {
        var socket = Path.Combine(_directory, "wayland-0");
        _desktop = new FakeDesktop(socket) { TypingVersion = null };
        _service = new FakeInputMethods(Path.Combine(_directory, "ibus"));
        _address = _service.Address;
        _typist = new DesktopTypist(socket, new X11SpareKeys(() => null), new InputMethodTypist(() => _address));
    }

    public void Dispose()
    {
        _service.Dispose();
        _desktop.Dispose();
        Directory.Delete(_directory, recursive: true);
        _desktop.Problems.Should().BeEmpty();
        _service.Problems.Should().BeEmpty();
    }

    private void TapShift()
    {
        Interlocked.Increment(ref _taps);
        _onTap?.Invoke();
    }

    private void Type(string text) => _typist.Type(text, () => { }, TapShift);

    private DisplayUnavailableException Refusal(string text) =>
        _typist.Invoking(t => t.Type(text, () => { }, TapShift)).Should().Throw<DisplayUnavailableException>().Which;

    [Theory]
    [InlineData("Привіт, Її Ґґ Hello @# é € 漢字 😀", "Привіт, Її Ґґ Hello @# é € 漢字 😀")]
    [InlineData("a\r\nb\nc\td\n", "a\nb\nc\td\n")]
    [InlineData("a\0\u001b\u007f\u0085b", "ab")]
    public void Text_arrives_and_the_users_input_method_is_active_again(string text, string typed)
    {
        Type(text);

        _service.Typed.Should().Be(typed);
        _taps.Should().Be(0);
        _service.Engine.Should().Be(FakeInputMethods.UsersEngine);
    }

    [Fact] // not a case above: attributes cannot hold half a character
    public void Half_a_character_is_left_out()
    {
        Type("a\ud83d" + "b\ude00");

        _service.Typed.Should().Be("ab");
    }

    [Fact]
    public void Texts_follow_each_other()
    {
        foreach (char c in "Привіт") Type(c.ToString());

        _service.Typed.Should().Be("Привіт");
        _service.Engine.Should().Be(FakeInputMethods.UsersEngine);
    }

    [Fact]
    public void Caps_Lock_is_left_alone()
    {
        _desktop.CapsLock = true;

        Type("Hello");

        _service.Typed.Should().Be("Hello");
        _desktop.CapsLock.Should().BeTrue();
    }

    [Fact]
    public void A_desktop_that_types_by_itself_does_not_need_the_service()
    {
        _desktop.TypingVersion = 6;

        Type("Hello");

        _desktop.Typed.Should().Be("Hello");
        _service.Connections.Should().Be(0);
        _taps.Should().Be(0);
    }

    [Fact]
    public void A_KWin_that_is_too_old_to_type_does_not_use_the_service()
    {
        _desktop.TypingVersion = 5;

        Refusal("a").Reason.Should().Be(UnavailableReason.UnsupportedSession);

        _service.Connections.Should().Be(0);
    }

    [Fact]
    public void A_long_text_goes_in_pieces_that_do_not_cut_characters()
    {
        string text = string.Concat(Enumerable.Repeat("Її 👩‍👩‍👧 ", 300));

        Type(text);

        _service.Typed.Should().Be(text);
        _service.TextSizes.Should().HaveCountGreaterThan(1).And.OnlyContain(size => size <= 2000);
        InputMethodTypist.Split(text).Should().OnlyContain(piece => !piece.StartsWith('\u200d') && !piece.EndsWith('\u200d'));
    }

    [Fact]
    public void A_character_that_is_too_long_for_one_piece_is_cut()
    {
        string text = "a" + new string('\u0301', 3000);

        var pieces = InputMethodTypist.Split(text);

        string.Concat(pieces).Should().Be(text);
        pieces.Should().OnlyContain(piece => piece.Length <= 1001);
    }

    [Fact]
    public void Without_a_text_field_nothing_is_typed()
    {
        _service.HasField = false;

        var refusal = Refusal("абв");

        refusal.Reason.Should().Be(UnavailableReason.Error);
        refusal.Message.Should().Contain("no text field").And.NotContain("абв");
        _service.Typed.Should().BeEmpty();
        _service.Engine.Should().Be(FakeInputMethods.UsersEngine);
        _taps.Should().Be(1);
    }

    [Fact]
    public void A_field_that_the_service_only_notices_with_a_key_gets_the_text()
    {
        _service.HasField = false;
        _onTap = () => _service.HasField = true;

        Type("Привіт\nb");

        _service.Typed.Should().Be("Привіт\nb");
        _service.Engine.Should().Be(FakeInputMethods.UsersEngine);
        _taps.Should().Be(1);
    }

    [Fact]
    public void A_key_press_that_fails_does_not_change_the_error()
    {
        _service.HasField = false;
        _onTap = () => throw new DisplayUnavailableException(UnavailableReason.HelperMissing, "gone");

        var refusal = Refusal("a");

        refusal.Reason.Should().Be(UnavailableReason.Error);
        refusal.Message.Should().Contain("no text field");
        _taps.Should().Be(1);
    }

    [Fact]
    public void The_text_waits_for_a_text_field_that_gets_the_focus_a_little_later()
    {
        _service.HasField = false;
        var later = Task.Run(async () =>
        {
            while (_service.Engine == FakeInputMethods.UsersEngine) await Task.Delay(5);
            await Task.Delay(50); // before a key press would help along
            _service.HasField = true;
        });

        Type("a");

        _service.Typed.Should().Be("a");
        later.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public void Enter_that_closes_the_text_field_ends_the_text()
    {
        _service.OnTyped = typed => { if (typed.EndsWith('\n')) _service.HasField = false; };

        var refusal = Refusal("a\nb");

        refusal.Reason.Should().Be(UnavailableReason.Error);
        refusal.Message.Should().Contain("not typed completely");

        _service.Typed.Should().Be("a\n");
        _service.Engine.Should().Be(FakeInputMethods.UsersEngine);
        _taps.Should().Be(0, "the field has really lost the focus");
    }

    [Fact]
    public void A_service_that_does_not_tell_about_text_fields_is_unsupported()
    {
        _service.TellsField = false;

        Refusal("a").Reason.Should().Be(UnavailableReason.UnsupportedSession);

        _service.Typed.Should().BeEmpty();
        _service.Engine.Should().Be(FakeInputMethods.UsersEngine);
    }

    [Fact]
    public void Without_the_service_typing_is_unsupported()
    {
        _address = null;

        Refusal("a").Reason.Should().Be(UnavailableReason.UnsupportedSession);
    }

    [Fact]
    public void An_address_where_nobody_listens_is_an_error()
    {
        _address = $"unix:path={Path.Combine(_directory, "gone")}";

        Refusal("a").Reason.Should().Be(UnavailableReason.Error);
    }

    [Fact]
    public void A_silent_service_is_an_error_after_two_seconds()
    {
        _service.Silent = true;
        var waited = Stopwatch.StartNew();

        Refusal("a").Reason.Should().Be(UnavailableReason.Error);

        waited.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(4));
        _service.Silent = false;
        Type("b");
        _service.Typed.Should().Be("b");
    }

    [Fact]
    public void A_service_that_ends_while_typing_is_an_error_without_the_text()
    {
        _service.OnTyped = _ => _service.HangUp();

        var refusal = Refusal("абв\nг");

        refusal.Reason.Should().Be(UnavailableReason.Error);
        refusal.ToString().Should().NotContainAny("абв", "г");
        _service.Typed.Should().Be("абв");
    }

    [Fact]
    public void An_input_method_that_the_user_chooses_meanwhile_stays()
    {
        _service.OnTyped = _ => _service.Engine = FakeInputMethods.OtherEngine;

        Type("a");

        _service.Engine.Should().Be(FakeInputMethods.OtherEngine);
    }

    [Fact]
    public void Without_an_input_method_before_there_is_none_afterwards()
    {
        _service.Engine = null;

        Type("a");

        _service.Typed.Should().Be("a");
        _service.Engine.Should().BeNull();
    }

    [Fact]
    public void Keys_pressed_on_the_device_meanwhile_reach_the_application()
    {
        Task<bool>? passed = null;
        _service.OnTyped = _ => passed ??= Task.Run(_service.PassesKeyOnAsync);

        Type("a\nb");

        passed!.Wait(TimeSpan.FromSeconds(2)).Should().BeTrue();
        passed.Result.Should().BeTrue();
    }

    [Fact]
    public void Input_that_becomes_unavailable_stops_the_text()
    {
        int asked = 0;

        _typist.Invoking(t => t.Type("a\nb", () =>
        {
            if (++asked == 3) throw new DisplayUnavailableException(UnavailableReason.NoPicture, "another user");
        }, TapShift)).Should().Throw<DisplayUnavailableException>().Which.Reason.Should().Be(UnavailableReason.NoPicture);

        _service.Typed.Should().Be("a\n");
        _service.Engine.Should().Be(FakeInputMethods.UsersEngine);
    }

    [Fact]
    public void Nothing_to_type_needs_no_service()
    {
        Type("\r");

        _service.Connections.Should().Be(0);
    }

    [Theory]
    [InlineData("wayland-1", null, "/home/a/.config/ibus/bus/0123-unix-wayland-1")]
    [InlineData(null, null, "/home/a/.config/ibus/bus/0123-unix-wayland-0")]
    [InlineData("wayland-0", "/settings", "/settings/ibus/bus/0123-unix-wayland-0")]
    public void The_address_comes_from_the_file_of_this_desktop(string? display, string? settings, string file)
    {
        var files = new Dictionary<string, string>
        {
            ["/etc/machine-id"] = "0123\n",
            [file] = "# comment\nIBUS_ADDRESS=unix:path=/tmp/x,guid=1\nIBUS_DAEMON_PID=7\n",
        };
        string? Variable(string name) => name switch
        {
            "WAYLAND_DISPLAY" => display,
            "XDG_CONFIG_HOME" => settings,
            "HOME" => "/home/a",
            _ => null,
        };

        InputMethodTypist.FindAddress(Variable, files.GetValueOrDefault).Should().Be("unix:path=/tmp/x,guid=1");
        files.Remove(file);
        InputMethodTypist.FindAddress(Variable, files.GetValueOrDefault).Should().BeNull();
        files.Remove("/etc/machine-id");
        InputMethodTypist.FindAddress(Variable, files.GetValueOrDefault).Should().BeNull();
    }

    [Fact]
    public void The_environment_can_name_the_address()
    {
        InputMethodTypist.FindAddress(name => name == "IBUS_ADDRESS" ? "unix:path=/tmp/y" : null, _ => null)
            .Should().Be("unix:path=/tmp/y");
    }
}
