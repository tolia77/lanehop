using Desktop.Commands;
using Desktop.Models;
using Desktop.Services;
using Desktop.Services.Files;
using Desktop.Services.Interfaces;
using Desktop.Tests.Commands.Fakes;
using Desktop.Tests.Services.Display;
using FluentAssertions;

namespace Desktop.Tests.Commands;

/// <summary>Input held by the viewer is let go when the picture is lost.</summary>
public sealed class CommandDispatcherScreenLossTests : IDisposable
{
    private static readonly CapabilityStatus NoPicture = CapabilityStatus.Unavailable(UnavailableReason.NoPicture);

    private readonly string _dir = Directory.CreateTempSubdirectory("desktop-tests-").FullName;
    private readonly LogService _log = TestLog.Create();
    private readonly AllowlistService _allowlist;
    private readonly ChangingDisplay _display = new();
    private readonly CommandDispatcher _dispatcher;

    public CommandDispatcherScreenLossTests()
    {
        _allowlist = new AllowlistService(_log, Path.Combine(_dir, "allowlist.json"));
        _dispatcher = Create(_display.Keyboard);
    }

    private CommandDispatcher Create(IKeyboardService keyboard, InputStateTracker? tracker = null) => new(
        new CommandJsonParser(), _log, _ => Task.CompletedTask, new FakeTerminalService(),
        new ProcessService(_log), new FakePowerService(), keyboard, _display.Mouse,
        tracker ?? new InputStateTracker(_log), _allowlist, _display);

    public void Dispose()
    {
        _dispatcher.Dispose();
        _allowlist.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private List<ushort> KeysUp => ((FakeKeyboardService)_display.Keyboard).KeyUpCalls;
    private List<int> ButtonsUp => ((FakeMouseService)_display.Mouse).MouseUpCalls;

    private async Task HoldAsync()
    {
        foreach (var request in new[]
        {
            """{"command":"keyboard.keyDown","payload":{"Key":17}}""",
            """{"command":"mouse.down","payload":{"Button":0}}""",
        })
            await _dispatcher.HandleRequestAsync(new CommandJsonParser().ParseRequest(request));
    }

    [Fact]
    public async Task A_lost_picture_releases_held_input_once()
    {
        await HoldAsync();

        _display.Change(screen: NoPicture);
        KeysUp.Should().Equal((ushort)17);
        ButtonsUp.Should().Equal(0);

        // Pressed by something else while the picture is still lost.
        await HoldAsync();
        _display.Change(screen: NoPicture);
        _display.Change(screen: CapabilityStatus.Available);
        KeysUp.Should().HaveCount(1);
        ButtonsUp.Should().HaveCount(1);
    }

    [Fact]
    public async Task Nothing_is_released_when_input_is_unavailable()
    {
        await HoldAsync();

        _display.Change(screen: NoPicture, input: CapabilityStatus.Unavailable(UnavailableReason.Error));

        KeysUp.Should().BeEmpty();
        ButtonsUp.Should().BeEmpty();
    }

    [Fact]
    public void A_failure_does_not_reach_the_other_listeners()
    {
        var tracker = new InputStateTracker(_log);
        tracker.OnKeyDown(17);
        using var failing = Create(new DisruptiveKeyboard(tracker), tracker);
        int told = 0;
        _display.StatusChanged += () => told++;

        _display.Invoking(d => d.Change(screen: NoPicture)).Should().NotThrow();

        told.Should().Be(1);
        _log.Snapshot().Should().Contain(l => l.Contains("releasing held input failed"));
    }

    [Fact]
    public void Dispose_stops_listening()
    {
        _dispatcher.Dispose();

        _display.Listeners.Should().Be(0);
    }

    /// <summary>Changes the held keys while they are being released, which the tracker does not survive.</summary>
    private sealed class DisruptiveKeyboard(InputStateTracker tracker) : IKeyboardService
    {
        public void KeyUp(ushort vk) => tracker.OnKeyDown((ushort)(vk + 1));
        public void KeyDown(ushort vk) { }
        public void Press(ushort vk, int holdMs = 30) { }
        public void TypeText(string text) { }
    }
}
