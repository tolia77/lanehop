using System.Collections.Concurrent;
using System.Diagnostics;
using Desktop.Platform.Linux;
using Desktop.Services;
using Desktop.Services.Display;
using FluentAssertions;
using static Desktop.Tests.Platform.Linux.FakeDesktop;

namespace Desktop.Tests.Platform.Linux;

/// <summary>Typing while an X11 application is in front, against a made-up desktop and X server.</summary>
public sealed class X11SpareKeysTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("desktop-tests-").FullName;
    private readonly FakeDesktop _desktop;
    private readonly FakeX11 _x11 = new();
    private readonly DesktopTypist _typist;

    public X11SpareKeysTests()
    {
        var socket = Path.Combine(_directory, "wayland-0");
        _desktop = new FakeDesktop(socket);
        _desktop.OnOtherKey = key =>
        {
            if (_desktop.CapsLock) _desktop.Problems.Enqueue("typed with Caps Lock on");
            _x11.Press(key);
        };
        _typist = new DesktopTypist(socket, new X11SpareKeys(_x11.Connect), new InputMethodTypist(() => null));
    }

    public void Dispose()
    {
        _x11.Dispose();
        _desktop.Dispose();
        Directory.Delete(_directory, recursive: true);
        _desktop.Problems.Should().BeEmpty();
    }

    /// <summary>This desktop types by itself, so it never needs a key press.</summary>
    private static void NoTap() => throw new InvalidOperationException("Shift was pressed.");

    private void Type(string text) => _typist.Type(text, () => { }, NoTap);

    private DisplayUnavailableException Refusal(string text) =>
        _typist.Invoking(t => t.Type(text, () => { }, NoTap)).Should().Throw<DisplayUnavailableException>().Which;

    private void KeysShouldBeCleared() => _x11.Meanings.Should().BeEmpty();

    [Theory]
    [InlineData(20)]
    [InlineData(3)]
    [InlineData(1)]
    public void Text_arrives_through_spare_keys_that_are_cleared_afterwards(int spareKeys)
    {
        _x11.EmptyKeys = [.. Enumerable.Range(200, spareKeys + 1).Reverse()]; // one of them is the desktop's own
        if (spareKeys == 1) _x11.EmptyKeys = [202, 200];
        const string Text = "Привіт, Її Ґґ Hello\t@# é € ннaaЖЖ漢字 😀\n";

        Type(Text);

        _x11.Typed.Should().Be(Text);
        _x11.Pressed.Should().NotContain(202);
        _x11.Pressed.Distinct().Should().HaveCount(Math.Min(spareKeys, 8));
        _desktop.Typed.Should().BeEmpty();
        KeysShouldBeCleared();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Without_an_X11_application_in_front_the_desktop_types(bool hasServer)
    {
        _x11.IsInFront = false;
        _x11.IsMissing = !hasServer;

        Type("Привіт");

        _desktop.Typed.Should().Be("Привіт");
        _x11.Pressed.Should().BeEmpty();
    }

    [Fact]
    public void The_way_changes_with_the_application_in_front()
    {
        _desktop.OnTyped = count =>
        {
            if (count == 8) _x11.IsInFront = false;
            return Reaction.Answer;
        };

        Type("абвгдежзик");

        _x11.Typed.Should().Be("абвгдежз");
        _desktop.Typed.Should().Be("ик");
        KeysShouldBeCleared();
    }

    [Theory]
    [InlineData('\n')]
    [InlineData('\t')]
    public void Enter_and_Tab_can_bring_another_application_to_the_front(char key)
    {
        _desktop.OnTyped = count =>
        {
            if (count == 3) _x11.IsInFront = false;
            return Reaction.Answer;
        };

        Type($"аб{key}вг");

        _x11.Typed.Should().Be($"аб{key}");
        _desktop.Typed.Should().Be("вг");
        KeysShouldBeCleared();
    }

    [Fact]
    public void Caps_Lock_is_off_for_the_text_and_on_again_afterwards()
    {
        _desktop.CapsLock = true;

        Type("Hello");

        _x11.Typed.Should().Be("Hello");
        _desktop.CapsLock.Should().BeTrue();
    }

    [Fact]
    public void Without_a_spare_key_nothing_is_typed()
    {
        _x11.EmptyKeys = [202];
        _desktop.CapsLock = true;

        Refusal("a").Reason.Should().Be(UnavailableReason.Error);

        _x11.Pressed.Should().BeEmpty();
        _desktop.Typed.Should().BeEmpty();
        _desktop.CapsLock.Should().BeTrue();
    }

    [Fact]
    public void An_X_server_that_refuses_is_an_error()
    {
        _x11.Fails = true;

        Refusal("a").Reason.Should().Be(UnavailableReason.Error);

        _x11.Pressed.Should().BeEmpty();
    }

    [Fact]
    public void A_frozen_X_server_is_an_error_after_two_seconds_and_blocks_one_thread_only()
    {
        _desktop.CapsLock = true;
        _x11.Freeze();
        for (int i = 0; i < 2; i++)
        {
            var waited = Stopwatch.StartNew();
            Refusal("a").Reason.Should().Be(UnavailableReason.Error);
            waited.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(1.9)).And.BeLessThan(TimeSpan.FromSeconds(3));
        }
        _x11.Connections.Should().Be(1);
        _x11.Pressed.Should().BeEmpty();
        _desktop.CapsLock.Should().BeTrue("the desktop itself still answers");

        _x11.Thaw();

        Type("Привіт");
        _x11.Typed.Should().Be("Привіт");
        KeysShouldBeCleared();
        _x11.Assignments.Take(2).Should().Equal([1, 0], "the late assignment is undone");
    }

    [Fact]
    public void Input_that_becomes_unavailable_stops_the_text_and_clears_the_keys()
    {
        _desktop.CapsLock = true;

        _typist.Invoking(t => t.Type("abc", () =>
        {
            if (_x11.Pressed.Count == 2) throw new DisplayUnavailableException(UnavailableReason.NoPicture, "another user");
        }, NoTap)).Should().Throw<DisplayUnavailableException>().Which.Reason.Should().Be(UnavailableReason.NoPicture);

        _x11.Typed.Should().Be("ab");
        _desktop.CapsLock.Should().BeTrue();
        KeysShouldBeCleared();
    }

    [Fact]
    public void A_lost_desktop_clears_the_keys_too()
    {
        _desktop.OnTyped = _ => Reaction.HangUp;

        Refusal("abc").Reason.Should().Be(UnavailableReason.Error);

        _x11.Typed.Should().Be("a");
        KeysShouldBeCleared();
    }

    /// <summary>
    /// An X server with one application, which asks for the meaning of a key only some time after the
    /// key was pressed.
    /// </summary>
    private sealed class FakeX11 : IDisposable
    {
        private const int HandlingMs = 10;

        private readonly BlockingCollection<(int Key, long PressedMs)> _unhandled = [];
        private readonly ConcurrentQueue<uint> _typed = new();
        private readonly ManualResetEventSlim _answers = new(true);
        private readonly Thread _application;
        private int _connections;

        public FakeX11()
        {
            _application = new Thread(Handle) { IsBackground = true };
            _application.Start();
        }

        public volatile bool IsInFront = true;
        public bool IsMissing { get; set; }
        public bool Fails { get; set; }
        public IReadOnlyList<int> EmptyKeys { get; set; } = [.. Enumerable.Range(190, 20).Reverse()];
        public int Connections => _connections;
        public ConcurrentDictionary<int, uint> Meanings { get; } = new();
        public ConcurrentQueue<int> Pressed { get; } = new();
        /// <summary>For each assignment, how many keys got a meaning.</summary>
        public ConcurrentQueue<int> Assignments { get; } = new();

        public string Typed => string.Concat(_typed.Select(k => k switch
        {
            0xFF0D => "\n",
            0xFF09 => "\t",
            0 => "<nothing>",
            < 0x100 => ((char)k).ToString(),
            _ => FakeDesktop.Character(k),
        }));

        public void Freeze() => _answers.Reset();

        public void Thaw() => _answers.Set();

        public void Press(int key)
        {
            Pressed.Enqueue(key);
            _unhandled.Add((key, Environment.TickCount64));
        }

        private void Handle()
        {
            foreach (var (key, pressedMs) in _unhandled.GetConsumingEnumerable())
            {
                Thread.Sleep((int)Math.Max(0, pressedMs + HandlingMs - Environment.TickCount64));
                _typed.Enqueue(Meanings.GetValueOrDefault(key));
            }
        }

        public IX11Keyboard? Connect()
        {
            Interlocked.Increment(ref _connections);
            _answers.Wait();
            return IsMissing ? null : new Connection(this);
        }

        public void Dispose()
        {
            _answers.Set();
            _unhandled.CompleteAdding();
            _application.Join();
        }

        private sealed class Connection(FakeX11 server) : IX11Keyboard
        {
            public bool ApplicationIsInFront() => server.Fails ? throw new IOException("refused") : server.IsInFront;

            public IReadOnlyList<int> FindEmptyKeys() => [.. server.EmptyKeys.Where(k => !server.Meanings.ContainsKey(k))];

            public void Assign(IReadOnlyList<int> keys, IReadOnlyList<uint> keysyms)
            {
                server.Assignments.Enqueue(keysyms.Count(k => k != 0));
                foreach (var (key, keysym) in keys.Zip(keysyms))
                    if (keysym == 0) server.Meanings.TryRemove(key, out _);
                    else server.Meanings[key] = keysym;
            }

            public void Dispose()
            {
            }
        }
    }
}
