using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Desktop.Platform.Linux;
using Desktop.Services;
using Desktop.Services.Display;
using FluentAssertions;
using static Desktop.Tests.Platform.Linux.FakeDesktop;

namespace Desktop.Tests.Platform.Linux;

/// <summary>Typing against a made-up desktop. Local sockets work on every system that runs the tests.</summary>
public sealed class DesktopTypistTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("desktop-tests-").FullName;
    private readonly string _socket;
    private readonly FakeDesktop _desktop;
    private readonly DesktopTypist _typist;

    public DesktopTypistTests()
    {
        _socket = Path.Combine(_directory, "wayland-0");
        _desktop = new FakeDesktop(_socket);
        _typist = new DesktopTypist(_socket, new X11SpareKeys(() => null), new InputMethodTypist(() => null));
    }

    public void Dispose()
    {
        _desktop.Dispose();
        Directory.Delete(_directory, recursive: true);
        _desktop.Problems.Should().BeEmpty();
    }

    /// <summary>This desktop types by itself, so it never needs a key press.</summary>
    private static void NoTap() => throw new InvalidOperationException("Shift was pressed.");

    private void Type(string text) => _typist.Type(text, () => { }, NoTap);

    private DisplayUnavailableException Refusal(string text) =>
        _typist.Invoking(t => t.Type(text, () => { }, NoTap)).Should().Throw<DisplayUnavailableException>().Which;

    [Theory]
    [InlineData("Привіт, Її Ґґ Hello @# é € 漢字 😀")]
    [InlineData("ннaaЖЖжж")]
    public void Text_arrives_as_it_is(string text)
    {
        Type(text);

        _desktop.Typed.Should().Be(text);
    }

    [Theory]
    [InlineData("a\r\nb\nc\td", "a\nb\nc\td")]
    [InlineData("a\0\u001b\u007f\u0085b", "ab")]
    public void Line_ends_and_tabs_are_keys_and_what_has_no_key_is_left_out(string text, string typed)
    {
        Type(text);

        _desktop.Typed.Should().Be(typed);
    }

    [Fact]
    public void Letters_get_the_number_that_layouts_use()
    {
        Type("Пґa漢");

        // Every KDE desktop has the library; without it the newer number still types the letter.
        var expected = NativeLibrary.TryLoad("libxkbcommon.so.0", out _)
            ? new uint[] { 0x6F0, 0x6AD, 'a', 0x01000000 + '漢' }
            : [0x01000000 + 'П', 0x01000000 + 'ґ', 'a', 0x01000000 + '漢'];
        _desktop.Keysyms.Should().Equal(expected);
    }

    [Fact] // not a case above: attributes cannot hold half a character
    public void Half_a_character_is_left_out()
    {
        Type("a\ud83d" + "b\ude00");

        _desktop.Typed.Should().Be("ab");
    }

    [Theory]
    [InlineData("")]
    [InlineData("\r")]
    public void Nothing_to_type_needs_no_desktop(string text)
    {
        Type(text);

        _desktop.Connections.Should().Be(0);
    }

    [Fact]
    public void Answers_may_arrive_in_pieces()
    {
        _desktop.Delivery = Delivery.Split;
        _desktop.CapsLock = true;

        Type("Привіт Hi");

        _desktop.Typed.Should().Be("Привіт Hi");
        _desktop.CapsLock.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Caps_Lock_does_not_change_the_text_and_is_on_again_afterwards(bool isRemapped)
    {
        _desktop.CapsLock = true;
        _desktop.CapsLockIsRemapped = isRemapped;

        Type("Hello");

        _desktop.Typed.Should().Be("Hello");
        _desktop.CapsLock.Should().BeTrue();
    }

    [Fact]
    public void Caps_Lock_that_stays_on_refuses_the_text()
    {
        _desktop.CapsLock = _desktop.CapsLockIsStuck = true;

        Refusal("Hello").Reason.Should().Be(UnavailableReason.Error);

        _desktop.Typed.Should().BeEmpty();
    }

    [Theory]
    [InlineData((int)Reaction.HangUp, true)]
    [InlineData((int)Reaction.FallSilent, false)]
    public void A_typed_text_is_a_success_even_if_turning_Caps_Lock_on_again_fails(int reaction, bool isOnAgain)
    {
        _desktop.CapsLock = true;
        _desktop.OnCapsLock = count => count == 2 ? (Reaction)reaction : Reaction.Answer;

        Type("Hello");

        _desktop.Typed.Should().Be("Hello");
        _desktop.CapsLock.Should().Be(isOnAgain);
    }

    [Fact]
    public void Without_the_state_of_Caps_Lock_text_is_typed_anyway()
    {
        _desktop.TellsState = false;

        Type("Hello");

        _desktop.Typed.Should().Be("Hello");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(5u)]
    public void A_desktop_without_the_request_is_unsupported(uint? version)
    {
        _desktop.TypingVersion = version;
        _desktop.CapsLock = true;

        Refusal("a").Reason.Should().Be(UnavailableReason.UnsupportedSession);

        _desktop.Typed.Should().BeEmpty();
        _desktop.CapsLock.Should().BeTrue();
    }

    [Theory]
    [InlineData((int)Reaction.HangUp)]
    [InlineData((int)Reaction.Refuse)]
    public void A_lost_connection_ends_the_text_and_the_next_one_works(int reaction)
    {
        _desktop.CapsLock = true;
        _desktop.OnTyped = count => count == 2 ? (Reaction)reaction : Reaction.Answer;

        var refusal = Refusal("абв");

        refusal.Reason.Should().Be(UnavailableReason.Error);
        refusal.ToString().Should().NotContainAny("абв", "б", "1073", "16778289", "keysym");
        _desktop.Typed.Should().Be("аб");
        _desktop.CapsLock.Should().BeTrue("the desktop itself still answers");

        _desktop.OnTyped = null;
        Type("г");
        _desktop.Typed.Should().Be("абг");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_silent_desktop_is_an_error_after_two_seconds(bool fromTheStart)
    {
        if (fromTheStart) _desktop.Silent = true;
        else _desktop.OnTyped = _ => Reaction.FallSilent;
        var waited = Stopwatch.StartNew();

        Refusal("ab").Reason.Should().Be(UnavailableReason.Error);

        waited.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(1.9)).And.BeLessThan(TimeSpan.FromSeconds(3));
        _desktop.Typed.Should().Be(fromTheStart ? "" : "a");

        _desktop.Silent = false;
        _desktop.OnTyped = null;
        Type("c");
        _desktop.Typed.Should().EndWith("c");
    }

    [Fact]
    public void A_desktop_that_accepts_nobody_does_not_hang_the_command()
    {
        var path = Path.Combine(_directory, "full");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen(1);
        var waiting = new List<Socket>();
        try
        {
            for (int i = 0; i < 4; i++)
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified) { Blocking = false };
                waiting.Add(socket);
                try { socket.Connect(new UnixDomainSocketEndPoint(path)); }
                catch (SocketException) { break; }
            }
            var waited = Stopwatch.StartNew();

            new DesktopTypist(path, new X11SpareKeys(() => null), new InputMethodTypist(() => null)).Invoking(t => t.Type("a", () => { }, NoTap)).Should().Throw<DisplayUnavailableException>();

            waited.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
        }
        finally
        {
            foreach (var socket in waiting) socket.Dispose();
        }
    }

    [Fact]
    public void Without_a_socket_text_is_refused()
    {
        foreach (var path in new[] { null, Path.Combine(_directory, "missing"), "/" + new string('x', 300) })
            new DesktopTypist(path, new X11SpareKeys(() => null), new InputMethodTypist(() => null)).Invoking(t => t.Type("a", () => { }, NoTap)).Should().Throw<DisplayUnavailableException>()
                .Which.Reason.Should().Be(UnavailableReason.Error);
    }

    [Fact]
    public void Input_that_becomes_unavailable_stops_the_text_and_restores_Caps_Lock()
    {
        _desktop.CapsLock = true;
        int asked = 0;

        _typist.Invoking(t => t.Type("abc", () =>
        {
            if (++asked == 3) throw new DisplayUnavailableException(UnavailableReason.NoPicture, "another user");
        }, NoTap)).Should().Throw<DisplayUnavailableException>().Which.Reason.Should().Be(UnavailableReason.NoPicture);

        _desktop.Typed.Should().Be("ab");
        _desktop.CapsLock.Should().BeTrue();
    }

    [Theory]
    [InlineData("wayland-1", "/run/user/1000", "/run/user/1000/wayland-1")]
    [InlineData(null, "/run/user/1000", "/run/user/1000/wayland-0")]
    [InlineData("/tmp/desktop", null, "/tmp/desktop")]
    [InlineData("wayland-1", null, null)]
    public void The_socket_comes_from_the_environment(string? display, string? directory, string? path)
    {
        WaylandConnection.FindSocket(name => name == "WAYLAND_DISPLAY" ? display : directory).Should().Be(path);
    }
}
