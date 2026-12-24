using System.Collections.Concurrent;
using System.Text.Json;
using Desktop.Commands;
using Desktop.Models;
using Desktop.Services;
using Desktop.Services.Files;
using Desktop.Services.Interfaces;
using Desktop.Tests.Commands.Fakes;
using Desktop.Tests.Services.Display;
using FluentAssertions;

namespace Desktop.Tests.Commands;

/// <summary>
/// Input held by the viewer is let go when the picture is lost or the permission is withdrawn.
/// </summary>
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

    private Task SendAsync(string request, CommandDispatcher? to = null) =>
        (to ?? _dispatcher).HandleRequestAsync(new CommandJsonParser().ParseRequest(request));

    private async Task HoldAsync()
    {
        await SendAsync("""{"command":"keyboard.keyDown","payload":{"Key":17}}""");
        await SendAsync("""{"command":"mouse.down","payload":{"Button":0}}""");
    }

    /// <summary>What the backend sends when the owner edits the permissions of a share.</summary>
    private Task PermitAsync(bool mouse, bool keyboard) => SendAsync(JsonSerializer.Serialize(new
    {
        command = "permissions.update",
        payload = new
        {
            recipient_user_id = "u-1",
            permissions = new { see_screen = true, access_mouse = mouse, access_keyboard = keyboard },
        },
    }));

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
    public async Task A_loss_during_a_press_releases_after_it()
    {
        using var keyboard = new SlowKeyboard();
        using var dispatcher = Create(keyboard);

        var press = Task.Run(() => SendAsync("""{"command":"keyboard.keyDown","payload":{"Key":17}}""", dispatcher));
        keyboard.Pressing.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        var loss = Task.Run(() => _display.Change(screen: NoPicture));
        await Task.WhenAny(loss, Task.Delay(200));
        keyboard.Finish.Set();
        await Task.WhenAll(press, loss).WaitAsync(TimeSpan.FromSeconds(10));

        keyboard.Events.Should().Equal("down 17", "up 17");
    }

    [Fact]
    public async Task A_key_that_repeats_after_the_loss_is_let_go_by_the_viewers_release()
    {
        await HoldAsync();
        _display.Change(screen: NoPicture);

        await HoldAsync();
        await SendAsync("""{"command":"keyboard.keyUp","payload":{"Key":17}}""");
        await SendAsync("""{"command":"mouse.up","payload":{"Button":0}}""");

        KeysUp.Should().HaveCount(2);
        ButtonsUp.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_move_is_accepted_without_a_picture()
    {
        _display.Change(screen: NoPicture);

        await SendAsync("""{"command":"mouse.move","payload":{"X":100,"Y":110}}""");

        ((FakeMouseService)_display.Mouse).MoveToCalls.Should().Equal((100, 110, null));
    }

    [Theory]
    [InlineData(true, true, 0, 0)]
    [InlineData(true, false, 1, 0)]
    [InlineData(false, true, 0, 1)]
    [InlineData(false, false, 1, 1)]
    public async Task A_withdrawn_permission_releases_only_what_it_covers(
        bool mouse, bool keyboard, int keysUp, int buttonsUp)
    {
        await HoldAsync();

        await PermitAsync(mouse, keyboard);
        await PermitAsync(mouse, keyboard);

        KeysUp.Should().HaveCount(keysUp);
        ButtonsUp.Should().HaveCount(buttonsUp);
    }

    [Fact]
    public async Task A_withdrawn_permission_releases_nothing_when_input_is_unavailable()
    {
        await HoldAsync();
        _display.Change(input: CapabilityStatus.Unavailable(UnavailableReason.Error));

        await PermitAsync(mouse: false, keyboard: false);

        KeysUp.Should().BeEmpty();
        ButtonsUp.Should().BeEmpty();
    }

    [Fact]
    public void A_failure_does_not_reach_the_other_listeners()
    {
        var tracker = new InputStateTracker(_log);
        tracker.KeyDown(17, new FakeKeyboardService(), InputSource.Relayed);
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

    /// <summary>Stays inside a press until told to finish it.</summary>
    private sealed class SlowKeyboard : IKeyboardService, IDisposable
    {
        public ConcurrentQueue<string> Events { get; } = new();
        public ManualResetEventSlim Pressing { get; } = new();
        public ManualResetEventSlim Finish { get; } = new();

        public void KeyDown(ushort vk)
        {
            Pressing.Set();
            Finish.Wait(TimeSpan.FromSeconds(10));
            Events.Enqueue($"down {vk}");
        }

        public void KeyUp(ushort vk) => Events.Enqueue($"up {vk}");
        public void Press(ushort vk, int holdMs = 30) { }
        public void TypeText(string text) { }

        public void Dispose()
        {
            Pressing.Dispose();
            Finish.Dispose();
        }
    }

    /// <summary>Changes the held keys while they are being released, which the tracker does not survive.</summary>
    private sealed class DisruptiveKeyboard(InputStateTracker tracker) : IKeyboardService
    {
        public void KeyUp(ushort vk) => tracker.KeyDown((ushort)(vk + 1), this, InputSource.Relayed);
        public void KeyDown(ushort vk) { }
        public void Press(ushort vk, int holdMs = 30) { }
        public void TypeText(string text) { }
    }
}
