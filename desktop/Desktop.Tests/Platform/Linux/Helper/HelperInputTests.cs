using System.Diagnostics;
using Desktop.Models;
using Desktop.Platform.Linux;
using Desktop.Platform.Linux.Helper;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Video;
using Desktop.Tests.Services.Display;
using FluentAssertions;
using HelperProtocol;
using ScreenHelper;

namespace Desktop.Tests.Platform.Linux.Helper;

/// <summary>
/// Mouse and keyboard from the app's services through the helper's real server to made-up devices.
/// </summary>
public sealed class HelperInputTests : IDisposable
{
    private const ushort VkShift = 0x10, VkControl = 0x11, VkAlt = 0x12, VkC = 0x43, VkF3 = 0x72, VkPrintScreen = 0x2C;
    private const ushort Shift = 42, Control = 29, Alt = 56, C = 46, PrintScreen = 99;

    private readonly string _directory = Directory.CreateTempSubdirectory("desktop-tests-").FullName;
    private readonly string _socket;
    private readonly string _desktopSocket;
    private readonly FakePictureSource _source = new();
    private readonly FakeDevices _devices = new();
    private readonly LogService _log = TestLog.Create();
    private readonly Dictionary<string, MonitorPlace> _monitors = [];
    private volatile ReplyStatus _access = ReplyStatus.Ok;
    private volatile bool _hangs;
    private volatile int _delayMs;
    private long _inputAskedAtMs;
    private RunningHelper? _helper;
    private IDisplayBackend? _backend;
    private string? _inputMethods;

    public HelperInputTests()
    {
        _socket = Path.Combine(_directory, "helper.sock");
        _desktopSocket = Path.Combine(_directory, "wayland-0");
    }

    public void Dispose()
    {
        _hangs = false;
        _backend?.Dispose();
        _helper?.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    private void StartHelper(TimeSpan? idleTimeout = null) => _helper = new RunningHelper(_socket, _ =>
    {
        if (Environment.CurrentManagedThreadId == _devices.ServingThread)
            Interlocked.Exchange(ref _inputAskedAtMs, Environment.TickCount64);
        while (_hangs) Thread.Sleep(10);
        Thread.Sleep(_delayMs);
        return _access;
    }, _source, _devices, idleTimeout);

    private readonly InputGate _gate = new();

    /// <summary>Opens the app's side and waits for input, and for the first picture if there is one.</summary>
    private IDisplayBackend Open()
    {
        _backend = new HelperDisplayBackendProvider(
            LinuxSessionKind.Wayland, _socket, new FakeDrawer().Start,
            name => _monitors.TryGetValue(name, out var place) ? place : null, _desktopSocket,
            connectX11: () => null, findInputMethods: () => _inputMethods).Open(_log, _gate);
        InputShouldBecome("available");
        if (_source.Status == ReplyStatus.Ok)
            SpinWait.SpinUntil(() => _backend.ScreenStatus.IsAvailable, 5000).Should().BeTrue();
        _devices.Forget();
        return _backend;
    }

    private void InputShouldBecome(string status, int withinMs = 5000)
    {
        SpinWait.SpinUntil(() => InputStatus == status, withinMs);
        InputStatus.Should().Be(status);
    }

    private string InputStatus => _backend!.InputStatus.WireReason ?? "available";

    private static DeviceEvent Key(ushort code, int value) => new(VirtualInput.KeyType, code, value);

    [LinuxFact]
    public void Keys_buttons_and_wheel_arrive_in_order()
    {
        StartHelper();
        var backend = Open();

        backend.Keyboard.KeyDown(VkControl);
        backend.Keyboard.Press(VkC, holdMs: 0);
        backend.Keyboard.KeyUp(VkControl);
        foreach (int button in new[] { 0, 1, 2 }) backend.Mouse.Click(button, 0);
        backend.Mouse.Scroll(2);
        backend.Mouse.Scroll(-1);

        _devices.Reported.Should().Equal(
            Key(Control, 1), Key(C, 1), Key(C, 0), Key(Control, 0),
            Key(0x110, 1), Key(0x110, 0), Key(0x111, 1), Key(0x111, 0), Key(0x112, 1), Key(0x112, 0),
            new(VirtualInput.RelativeType, 8, 2), new(VirtualInput.RelativeType, 11, 240),
            new(VirtualInput.RelativeType, 8, -1), new(VirtualInput.RelativeType, 11, -120));
    }

    [LinuxFact]
    public void The_pointer_goes_to_the_shown_point_and_stays_there_during_a_drag()
    {
        StartHelper();
        var mouse = Open().Mouse; // the monitor has 4 x 3 pixels

        mouse.MoveTo(0, 0, new PictureSize(8, 6));
        mouse.MouseDown(0);
        mouse.MoveTo(4, 3, new PictureSize(8, 6));
        mouse.MouseUp(0);

        _devices.Places.Select(p => (p.X * 4 / 65536, p.Y * 3 / 65536)).Should().Equal((0, 0), (2, 1));
        _devices.Reported.Select(e => e.Type).Should().Equal([3, 3, 1, 3, 3, 1]);
    }

    [LinuxFact]
    public void With_several_monitors_the_pointer_lands_on_the_shown_one()
    {
        _source.Monitor = "DP-2";
        _source.MonitorCount = 2;
        _monitors["DP-2"] = new(new MonitorArea(1920, 0, 1920, 1080), new MonitorArea(0, 0, 3840, 1080));
        StartHelper();
        var mouse = Open().Mouse;

        mouse.MoveTo(640, 360, new PictureSize(1280, 720));

        _devices.Places.Select(p => (p.X * 3840 / 65536, p.Y * 1080 / 65536)).Should().Equal((2880, 540));
    }

    [LinuxFact]
    public void A_monitor_that_is_not_found_refuses_the_mouse_but_not_the_keys()
    {
        _source.MonitorCount = 2;
        StartHelper();
        var backend = Open();

        backend.Invoking(b => b.Mouse.MoveTo(1, 1, null)).Should().Throw<DisplayUnavailableException>();
        backend.Invoking(b => b.Mouse.Click()).Should().Throw<DisplayUnavailableException>();
        backend.Invoking(b => b.Mouse.Scroll(1)).Should().Throw<DisplayUnavailableException>();
        _devices.Reported.Should().BeEmpty();

        backend.Keyboard.KeyDown(VkC);
        _devices.Held.Should().Equal(C);
        InputStatus.Should().Be("available");
    }

    [LinuxFact]
    public void Before_the_first_picture_a_move_only_wakes_the_screen()
    {
        _source.Status = ReplyStatus.NoPicture;
        StartHelper();
        var backend = Open();
        backend.ScreenStatus.Reason.Should().Be(UnavailableReason.NoPicture);
        Thread.Sleep(1200);
        _devices.Reported.Should().BeEmpty("connecting wakes nothing");

        for (int i = 1; i <= 2; i++)
        {
            backend.Invoking(b => b.Mouse.MoveTo(100, 100, null)).Should().Throw<DisplayUnavailableException>()
                .Which.Reason.Should().Be(UnavailableReason.NoPicture);
            _devices.Places.Length.Should().BeGreaterThan(i - 1);
        }
        _devices.Places.Should().OnlyContain(p => Math.Abs(p.X - 32768) < 100 && Math.Abs(p.Y - 32768) < 100);
    }

    [LinuxFact]
    public void Moving_to_the_same_point_again_still_moves_the_pointer()
    {
        StartHelper();
        var mouse = Open().Mouse;
        mouse.MoveTo(1, 1, null);
        var point = _devices.Places.Single();
        _devices.Forget();

        mouse.MoveTo(1, 1, null);

        _devices.Places.Should().HaveCount(2);
        _devices.Places[0].Should().NotBe(point);
        _devices.Places[1].Should().Be(point);
    }

    [LinuxFact]
    public void Unknown_keys_are_ignored_and_no_key_gets_into_a_log()
    {
        StartHelper();
        var backend = Open();

        backend.Keyboard.KeyDown(0xE7);
        backend.Keyboard.Press(VkC, 0);

        _devices.Reported.Should().Equal(Key(C, 1), Key(C, 0));
        _log.Snapshot().Should().ContainSingle(l => l.Contains("without a mapping"))
            .Which.Should().NotContain("231").And.NotContain("E7");
        _helper!.Log.Should().OnlyContain(l => l == "ready" || l.StartsWith("serving user"));
    }

    /// <summary>Neither the text nor one of its characters or their numbers.</summary>
    private void LogShouldNotTell(string text)
    {
        var secrets = text.SelectMany(c => new[] { $"{c}", $"{0x01000000 + c}", $"{0x01000000 + c:x}" }).ToArray();
        _log.Snapshot().Should().NotContain(l => secrets.Any(s => l.Contains(s, StringComparison.OrdinalIgnoreCase)));
    }

    [LinuxFact]
    public void Text_is_typed_by_the_desktop_and_reaches_neither_the_helper_nor_a_log()
    {
        using var desktop = new FakeDesktop(_desktopSocket);
        StartHelper();
        var backend = Open();

        backend.Keyboard.TypeText("Привіт");

        desktop.Typed.Should().Be("Привіт");
        desktop.Problems.Should().BeEmpty();
        _devices.Reported.Should().BeEmpty();
        LogShouldNotTell("Привіт");
    }

    [LinuxFact]
    public void A_desktop_that_cannot_type_refuses_text_but_not_keys()
    {
        using var desktop = new FakeDesktop(_desktopSocket) { TypingVersion = null };
        StartHelper();
        var backend = Open();

        backend.Invoking(b => b.Keyboard.TypeText("Привіт")).Should().Throw<DisplayUnavailableException>()
            .Which.Reason.Should().Be(UnavailableReason.UnsupportedSession);
        LogShouldNotTell("Привіт");

        InputStatus.Should().Be("available");
        backend.Keyboard.KeyDown(VkC);
        _devices.Held.Should().Equal(C);
    }

    [LinuxFact]
    public void A_text_stops_when_input_must_no_longer_go_to_the_helper()
    {
        using var desktop = new FakeDesktop(_desktopSocket);
        desktop.OnTyped = _ =>
        {
            _gate.IsClosed = true;
            return default;
        };
        StartHelper();
        var backend = Open();

        backend.Invoking(b => b.Keyboard.TypeText("Привіт")).Should().Throw<DisplayUnavailableException>()
            .Which.Reason.Should().Be(UnavailableReason.PermissionRequired);

        desktop.Typed.Should().Be("П");
    }

    [LinuxFact]
    public void Text_presses_Shift_through_the_helper_when_no_text_field_is_known()
    {
        using var desktop = new FakeDesktop(_desktopSocket) { TypingVersion = null };
        using var service = new FakeInputMethods(Path.Combine(_directory, "ibus")) { HasField = false };
        _inputMethods = service.Address;
        StartHelper();
        var backend = Open();
        var noticed = Task.Run(() =>
        {
            SpinWait.SpinUntil(() => _devices.Reported.Length == 2, 5000);
            service.HasField = true;
        });

        backend.Keyboard.TypeText("Привіт");

        noticed.Wait(1000).Should().BeTrue();
        service.Typed.Should().Be("Привіт");
        service.Problems.Should().BeEmpty();
        _devices.Reported.Should().Equal(Key(Shift, 1), Key(Shift, 0));
        LogShouldNotTell("Привіт");
    }

    [LinuxFact]
    public void Shift_that_the_viewer_holds_stays_down_while_text_looks_for_a_field()
    {
        using var desktop = new FakeDesktop(_desktopSocket) { TypingVersion = null };
        using var service = new FakeInputMethods(Path.Combine(_directory, "ibus")) { HasField = false };
        _inputMethods = service.Address;
        StartHelper();
        var backend = Open();
        backend.Keyboard.KeyDown(VkShift);

        backend.Invoking(b => b.Keyboard.TypeText("a")).Should().Throw<DisplayUnavailableException>();

        _devices.Reported.Should().Equal(Key(Shift, 1));
        backend.Keyboard.KeyUp(VkShift);
        backend.Invoking(b => b.Keyboard.TypeText("a")).Should().Throw<DisplayUnavailableException>();
        _devices.Reported.Should().Equal(Key(Shift, 1), Key(Shift, 0), Key(Shift, 1), Key(Shift, 0));
    }

    [LinuxFact]
    public void Text_is_refused_while_input_is_unavailable()
    {
        using var desktop = new FakeDesktop(_desktopSocket);
        StartHelper();
        var backend = Open();

        _access = ReplyStatus.OtherUser;
        InputShouldBecome("no_picture", 1000);
        backend.Invoking(b => b.Keyboard.TypeText("Привіт")).Should().Throw<DisplayUnavailableException>()
            .Which.Reason.Should().Be(UnavailableReason.NoPicture);

        _hangs = true;
        InputShouldBecome("helper_missing");
        backend.Invoking(b => b.Keyboard.TypeText("Привіт")).Should().Throw<DisplayUnavailableException>()
            .Which.Reason.Should().Be(UnavailableReason.HelperMissing);
        desktop.Connections.Should().Be(0);
        LogShouldNotTell("Привіт");
    }

    [LinuxTheory]
    [InlineData(new[] { VkAlt, VkPrintScreen })]
    [InlineData(new[] { VkPrintScreen, VkAlt })]
    [InlineData(new[] { VkControl, VkAlt, VkF3 })]
    [InlineData(new[] { VkF3, VkAlt, VkControl })]
    [InlineData(new[] { VkControl, VkF3, VkAlt })]
    public void The_last_key_of_a_system_combination_is_not_pressed(ushort[] keys)
    {
        StartHelper();
        var keyboard = Open().Keyboard;
        foreach (ushort key in keys[..^1]) keyboard.KeyDown(key);
        var held = _devices.Held;

        keyboard.Invoking(k => k.KeyDown(keys[^1])).Should().Throw<InvalidOperationException>();

        _devices.Held.Should().Equal(held).And.HaveCount(keys.Length - 1);
        keyboard.KeyDown(VkC);
        _devices.Held.Should().Contain(C);
        InputStatus.Should().Be("available");
        _devices.Opened.Should().Be(2, "the connection stays");
    }

    [LinuxFact]
    public void Print_screen_alone_works()
    {
        StartHelper();
        Open().Keyboard.Press(VkPrintScreen, 0);

        _devices.Reported.Should().Equal(Key(PrintScreen, 1), Key(PrintScreen, 0));
    }

    [LinuxFact]
    public void The_first_key_is_sent_only_after_the_devices_have_settled()
    {
        StartHelper();
        var opened = Stopwatch.StartNew();
        _backend = new HelperDisplayBackendProvider(LinuxSessionKind.Wayland, _socket, new FakeDrawer().Start).Open(_log);
        SpinWait.SpinUntil(() => _devices.Open == 2, 5000);
        opened.Restart();
        _backend.Invoking(b => b.Keyboard.KeyDown(VkC)).Should().Throw<DisplayUnavailableException>();

        InputShouldBecome("available");

        opened.ElapsedMilliseconds.Should().BeGreaterThan(350);
        _backend.Keyboard.KeyDown(VkC);
        _devices.Held.Should().Equal(C);
    }

    [LinuxFact]
    public void A_held_key_stays_down_while_nothing_else_happens_and_is_released_when_the_app_hangs()
    {
        var idle = TimeSpan.FromMilliseconds(1500);
        StartHelper(idle);
        Open().Keyboard.KeyDown(VkShift);
        Thread.Sleep(2 * idle);
        _devices.Held.Should().Equal([Shift], "the app keeps asking");

        // An app that sends nothing more.
        using var silent = HelperSocket.Connect(_socket);
        silent.Send(Messages.InputRequest(InputEvent.Key(Alt, true)), [], idle);
        SpinWait.SpinUntil(() => _devices.Held.Contains(Alt), 1000).Should().BeTrue();

        SpinWait.SpinUntil(() => !_devices.Held.Contains(Alt), 5000).Should().BeTrue();
        _devices.Held.Should().Equal(Shift);
    }

    [LinuxFact]
    public void A_user_switch_releases_everything_and_input_returns_by_itself()
    {
        StartHelper();
        var backend = Open();
        backend.Keyboard.KeyDown(VkShift);
        backend.Mouse.MouseDown(0);

        _access = ReplyStatus.OtherUser;

        SpinWait.SpinUntil(() => _devices.Open == 0, 1000).Should().BeTrue();
        _devices.Held.Should().BeEmpty();
        InputShouldBecome("no_picture", 1000);
        backend.Invoking(b => b.Keyboard.KeyDown(VkC)).Should().Throw<DisplayUnavailableException>()
            .Which.Reason.Should().Be(UnavailableReason.NoPicture);

        _access = ReplyStatus.Ok;
        InputShouldBecome("available");
    }

    [LinuxFact]
    public void Without_virtual_devices_input_is_an_error_and_the_picture_works()
    {
        _devices.Fail = true;
        StartHelper();
        _backend = new HelperDisplayBackendProvider(LinuxSessionKind.Wayland, _socket, new FakeDrawer().Start).Open(_log);

        InputShouldBecome("error");
        SpinWait.SpinUntil(() => _backend.ScreenStatus.IsAvailable, 5000).Should().BeTrue();
        Thread.Sleep(1500);
        InputStatus.Should().Be("error");
        _log.Snapshot().Should().ContainSingle(l => l.Contains("virtual keyboard and mouse"));
        _helper!.Log.Should().ContainSingle(l => l.Contains("virtual keyboard and mouse"));

        _devices.Fail = false;
        InputShouldBecome("available");
    }

    [LinuxFact]
    public void Devices_that_break_while_in_use_are_opened_again()
    {
        StartHelper();
        var backend = Open();
        _devices.Fail = true;

        backend.Invoking(b => b.Keyboard.KeyDown(VkC)).Should().Throw<DisplayUnavailableException>()
            .Which.Reason.Should().Be(UnavailableReason.Error);
        InputStatus.Should().Be("error");

        _devices.Fail = false;
        InputShouldBecome("available");
        _devices.Open.Should().Be(2);
        _devices.Held.Should().BeEmpty();
    }

    [LinuxFact]
    public void A_helper_that_hangs_blocks_a_key_no_longer_than_its_reply_timeout()
    {
        StartHelper();
        var backend = Open();
        _hangs = true;

        var waited = Stopwatch.StartNew();
        var keys = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            backend.Invoking(b => b.Keyboard.KeyDown(VkC)).Should().Throw<DisplayUnavailableException>()
                .Which.Reason.Should().Be(UnavailableReason.HelperMissing))).ToArray();
        Task.WaitAll(keys);

        waited.ElapsedMilliseconds.Should().BeLessThan(HelperClient.ReplyTimeoutMs + 400);
        InputStatus.Should().Be("helper_missing");
        _hangs = false;
        InputShouldBecome("available");
    }

    [LinuxFact]
    public void A_release_that_gets_lost_behind_other_requests_of_a_slow_helper_ends_the_connection()
    {
        StartHelper();
        var backend = Open();
        backend.Keyboard.KeyDown(VkShift);

        // Slow, but always within the reply timeout. The release waits behind a key and the regular
        // request, which together take longer than it may.
        _delayMs = 400;
        long before = Interlocked.Read(ref _inputAskedAtMs);
        SpinWait.SpinUntil(() => Interlocked.Read(ref _inputAskedAtMs) != before, 5000).Should().BeTrue();
        long asked = Interlocked.Read(ref _inputAskedAtMs); // the next regular request is 900 ms later
        Thread.Sleep(750);
        var key = Task.Run(() => backend.Keyboard.KeyDown(VkC));
        Thread.Sleep((int)Math.Max(0, asked + 960 - Environment.TickCount64));

        backend.Invoking(b => b.Keyboard.KeyUp(VkShift)).Should().Throw<DisplayUnavailableException>()
            .Which.Reason.Should().Be(UnavailableReason.HelperMissing);
        InputStatus.Should().Be("helper_missing");

        key.Wait();
        SpinWait.SpinUntil(() => _devices.Held.Length == 0, 2000).Should().BeTrue();
        _delayMs = 0;
        InputShouldBecome("available");
        _devices.Held.Should().BeEmpty();
    }

    [LinuxFact]
    public void Without_the_shown_monitor_a_move_wakes_a_blank_screen_and_sends_nothing_otherwise()
    {
        _source.MonitorCount = 2;
        StartHelper();
        var backend = Open();
        void MoveShouldBeRefused() => backend.Invoking(b => b.Mouse.MoveTo(1, 1, null))
            .Should().Throw<DisplayUnavailableException>();
        MoveShouldBeRefused();
        _devices.Reported.Should().BeEmpty();

        _source.Status = ReplyStatus.NoPicture;
        SpinWait.SpinUntil(() =>
        {
            backend.Screen!.Capture();
            Thread.Sleep(30);
            return backend.ScreenStatus.Reason == UnavailableReason.NoPicture;
        }, 5000).Should().BeTrue();

        MoveShouldBeRefused();
        int places = _devices.Places.Length;
        places.Should().BePositive();
        MoveShouldBeRefused();
        _devices.Places.Length.Should().BeGreaterThan(places);
    }

    [LinuxFact]
    public void The_helper_logs_missing_devices_once_per_connection_until_there_are_some()
    {
        _devices.Fail = true;
        using var helper = new RunningHelper(_socket, _ => ReplyStatus.Ok, _source, _devices, logSpacing: TimeSpan.Zero);
        ReplyStatus Ask(HelperSocket socket, params InputEvent[] events)
        {
            var buffer = new byte[Messages.MaxSize];
            socket.Send(Messages.InputRequest(events), [], TimeSpan.FromSeconds(1));
            var received = socket.Receive(buffer, TimeSpan.FromSeconds(1));
            return Messages.ReadReply(buffer.AsSpan(0, received.Length), []).Status;
        }
        void LinesShouldBe(int count) => helper.Log.Count(l => l.Contains("virtual keyboard and mouse")).Should().Be(count);

        using var first = HelperSocket.Connect(_socket);
        for (int i = 0; i < 3; i++) Ask(first).Should().Be(ReplyStatus.NoInputDevice);
        LinesShouldBe(1);
        using var second = HelperSocket.Connect(_socket);
        for (int i = 0; i < 3; i++) Ask(second).Should().Be(ReplyStatus.NoInputDevice);
        LinesShouldBe(2);

        _devices.Fail = false;
        Ask(first).Should().Be(ReplyStatus.Ok);
        _devices.Fail = true;
        for (int i = 0; i < 3; i++) Ask(first, InputEvent.Key(C, true)).Should().Be(ReplyStatus.NoInputDevice);
        LinesShouldBe(3);
    }

    [LinuxFact]
    public void Closing_the_app_releases_everything()
    {
        StartHelper();
        var backend = Open();
        backend.Keyboard.KeyDown(VkShift);

        backend.Dispose();

        SpinWait.SpinUntil(() => _devices.Open == 0, 1000).Should().BeTrue();
        _devices.Held.Should().BeEmpty();
        backend.Invoking(b => b.Keyboard.KeyDown(VkC)).Should().Throw<DisplayUnavailableException>();
    }

    [Fact]
    public void Every_key_that_works_on_X11_has_a_place_on_the_virtual_keyboard_and_no_other_key()
    {
        var keys = Enumerable.Range(0, 65536).Select(vk => (ushort)vk).ToList();

        keys.Where(vk => VkToLinuxKeyMap.TryGetLinuxKey(vk, out _))
            .Should().Equal(keys.Where(vk => VkToKeysymMap.TryGetKeysym(vk, out _)));
        VkToLinuxKeyMap.LinuxKeys.Distinct().Should().BeEquivalentTo(KeyList.All);
    }

    [Theory]
    [InlineData('A', 30)]
    [InlineData('Z', 44)]
    [InlineData('P', 25)]
    [InlineData('0', 11)]
    [InlineData('1', 2)]
    [InlineData(0x70, 59)]  // F1
    [InlineData(0x79, 68)]  // F10
    [InlineData(0x7A, 87)]  // F11
    [InlineData(0x7B, 88)]  // F12
    [InlineData(0x7C, 183)] // F13
    [InlineData(0x87, 194)] // F24
    [InlineData(0x60, 82)]  // keypad 0
    public void Keys_have_the_numbers_of_the_kernel(int vk, int expected)
    {
        VkToLinuxKeyMap.TryGetLinuxKey((ushort)vk, out ushort key).Should().BeTrue();
        key.Should().Be((ushort)expected);
    }
}
