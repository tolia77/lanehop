using System.Diagnostics;
using Desktop.Platform.Linux;
using Desktop.Platform.Linux.Helper;
using Desktop.Platform.Linux.Sharing;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Video;
using Desktop.Tests.Services.Display;
using FluentAssertions;
using static Desktop.Services.UnavailableReason;

namespace Desktop.Tests.Platform.Linux.Sharing;

/// <summary>
/// When the desktop's own sharing stands in for the helper, when it asks the person at the device,
/// and what the app says meanwhile. The helper and the desktop are made up; the rest is real.
/// </summary>
public sealed class HelperOrSharingBackendTests : IDisposable
{
    private const string Wanted = "permission_required/permission_required";
    private const string Works = "available/available";
    private const ushort VkA = 65, VkShift = 0x10, VkControl = 0x11, VkAlt = 0x12, VkF1 = 0x70;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    /// <summary>Longer than everything that could still happen by itself.</summary>
    private const int LongMs = 900;

    private readonly string _directory = Directory.CreateTempSubdirectory("desktop-tests-").FullName;
    private readonly FakePortal _portal = new();
    private readonly FakePower _power = new();
    private readonly LogService _log = TestLog.Create();
    private readonly string _socket;
    private readonly InputGate _gate = new();
    private FakeHelper _helper = new(HelperMissing, HelperMissing);
    private HelperOrSharingBackend? _backend;
    private Timer? _viewer;
    private string? _inputMethods;
    private volatile bool _inFront = true;
    private volatile ScreenFrame? _seen;

    public HelperOrSharingBackendTests() => _socket = Path.Combine(_directory, "wayland-0");

    private string PermissionFile => Path.Combine(_directory, "data", "sharing.json");

    public void Dispose()
    {
        Leave();
        _backend?.Dispose();
        // INV-6, for everything the tests did.
        _log.Snapshot().Should().NotContain(line => line.Contains("secret") || line.Contains("Привіт"));
        Directory.Delete(_directory, recursive: true);
    }

    private HelperOrSharingBackend Open(UnavailableReason screen = HelperMissing, UnavailableReason input = HelperMissing)
    {
        _helper = new FakeHelper(screen, input);
        var sharing = new SharingDisplay(
            _portal, new SharingPermissionStore(PermissionFile, _log),
            new DesktopTypist(_socket, new X11SpareKeys(() => null), new InputMethodTypist(() => _inputMethods)), _log,
            () => _power, () => _inFront,
            new SharingTimes(Idle: 500, Dialog: 300, Retry: 100, Search: 100, Farewell: 150, InputWait: 1000));
        return _backend = new HelperOrSharingBackend(_helper, sharing, _gate, _log, patienceMs: 200);
    }

    private void Restart()
    {
        Leave();
        _backend!.Dispose();
        Open();
    }

    /// <summary>Takes pictures like the capture loop, which goes on while there are none.</summary>
    private void Connect()
    {
        ScreenFrame? spare = null;
        var sync = new object();
        _viewer = new Timer(_ =>
        {
            if (!Monitor.TryEnter(sync)) return;
            try
            {
                if (_backend!.Screen.Capture(spare) is not { Outcome: ScreenCaptureOutcome.New } result) return;
                (spare, _seen) = (_seen, result.Frame);
            }
            finally { Monitor.Exit(sync); }
        }, null, 0, 20);
    }

    private void Leave()
    {
        using var ended = new ManualResetEvent(false);
        if (_viewer?.Dispose(ended) == true) ended.WaitOne();
        _viewer = null;
    }

    /// <summary>With a viewer who has allowed everything and sees the first picture.</summary>
    private HelperOrSharingBackend OpenShared()
    {
        var backend = Open();
        Connect();
        Until(() => _portal.HasDialog);
        _portal.AnswerAllow();
        Until(() => _seen?.Pixels[0] == 7);
        ShouldBecome(Works);
        return backend;
    }

    private string Status => $"{_backend!.ScreenStatus.WireReason ?? "available"}/{_backend.InputStatus.WireReason ?? "available"}";

    private void ShouldBecome(string status)
    {
        SpinWait.SpinUntil(() => Status == status, Deadline);
        Status.Should().Be(status);
    }

    private static void Until(Func<bool> condition) => SpinWait.SpinUntil(condition, Deadline).Should().BeTrue();

    // The choice between helper and sharing

    [Theory]
    [InlineData(HelperMissing, HelperMissing)]
    [InlineData(GpuUnsupported, None)]
    public void Sharing_stands_in_for_picture_and_control(UnavailableReason screen, UnavailableReason input)
    {
        var backend = Open(screen, input);
        Connect();
        Until(() => _portal.HasDialog);
        _portal.AnswerAllow();

        Until(() => _seen?.Pixels[0] == 7);
        backend.Keyboard.Press(VkA, 0);
        _portal.Current.Events.Should().Equal("key 30 down", "key 30 up");
        _helper.Keys.KeyDownCalls.Should().BeEmpty();
        Status.Should().Be(Works);
    }

    [Theory]
    [InlineData(NoPicture, None)]      // a blanked screen
    [InlineData(NoPicture, NoPicture)] // another user
    [InlineData(Error, Error)]         // a refused app
    [InlineData(None, None)]           // it works
    public void Any_other_answer_of_the_helper_stays_and_no_sharing_is_tried(UnavailableReason screen, UnavailableReason input)
    {
        Open(screen, input);
        string before = Status;
        Connect();

        Thread.Sleep(LongMs);

        Status.Should().Be(before);
        _backend!.CanRequestPermission.Should().BeFalse();
        _portal.Searches.Should().Be(0);
        _portal.Attempts.Should().BeEmpty();
    }

    [Fact]
    public void A_helper_that_only_restarts_is_waited_for()
    {
        Open(None, None);
        Connect();
        _helper.Become(HelperMissing, HelperMissing);
        Thread.Sleep(50);
        _helper.Become(None, None);

        Thread.Sleep(LongMs);

        _portal.Searches.Should().Be(0);
    }

    [Fact]
    public void A_helper_that_returns_takes_over_without_a_new_connection()
    {
        var backend = OpenShared();
        var (screen, keyboard, mouse) = (backend.Screen, backend.Keyboard, backend.Mouse);
        keyboard.KeyDown(VkShift);

        _helper.Become(None, None);

        Until(() => _seen?.Pixels[0] == FakeHelper.Color);
        Until(() => _portal.Current.Closed);
        _portal.Current.Events.Should().Equal("key 42 down", "key 42 up", "closed");
        (backend.Screen, backend.Keyboard, backend.Mouse).Should().Be((screen, keyboard, mouse));
        keyboard.KeyDown(VkA);
        _helper.Keys.KeyDownCalls.Should().Equal(VkA);
        Status.Should().Be(Works);
        _portal.Sessions.Should().ContainSingle();
    }

    [Fact]
    public void Open_sharing_stays_until_the_helper_has_a_picture()
    {
        OpenShared();

        _helper.Become(NoPicture, None);
        Thread.Sleep(LongMs);

        _portal.Current.Closed.Should().BeFalse();
        Status.Should().Be(Works);
    }

    [Fact]
    public void A_key_held_through_the_helper_is_released_there_when_sharing_takes_over()
    {
        var backend = Open(None, None);
        backend.Keyboard.KeyDown(VkShift);
        backend.Mouse.MouseDown(1);

        _helper.Become(GpuUnsupported, None);

        ShouldBecome(Wanted);
        _helper.Keys.KeyUpCalls.Should().Equal(VkShift);
        _helper.Pointer.MouseUpCalls.Should().Equal(1);
    }

    [Fact]
    public void A_refusal_holds_when_the_monitor_of_an_unreadable_card_goes_dark()
    {
        var backend = Open(GpuUnsupported, None);
        Connect();
        Until(() => _portal.HasDialog);
        _portal.AnswerRefuse();
        ShouldBecome(Wanted);

        _helper.Become(NoPicture, None);
        Thread.Sleep(LongMs);

        Status.Should().Be(Wanted);
        backend.Invoking(b => b.Keyboard.KeyDown(VkA)).Should().Throw<DisplayUnavailableException>();
        _helper.Keys.KeyDownCalls.Should().BeEmpty();

        _helper.Become(None, None);
        ShouldBecome(Works);
    }

    [Fact]
    public void A_returning_helper_closes_the_dialog()
    {
        Open();
        Connect();
        Until(() => _portal.HasDialog);

        _helper.Become(None, None);

        Until(() => !_portal.HasDialog);
        ShouldBecome(Works);
    }

    [Theory]
    [InlineData(HelperMissing, HelperMissing, "helper_missing/helper_missing")]
    [InlineData(GpuUnsupported, None, "gpu_unsupported/available")]
    public void Without_sharing_the_reason_of_the_helper_stays(UnavailableReason screen, UnavailableReason input, string status)
    {
        _portal.Missing = "no such library";
        Open(screen, input);
        Connect();

        Until(() => _portal.Searches > 2);

        Status.Should().Be(status);
        _portal.Attempts.Should().BeEmpty();
        _log.Snapshot().Should().ContainSingle(line => line.Contains("no such library"));

        _portal.Missing = null; // installed meanwhile
        ShouldBecome(Wanted);
    }

    // The permission

    [Fact]
    public void Nobody_is_asked_before_a_viewer_connects()
    {
        Open();
        ShouldBecome(Wanted);
        _backend!.CanRequestPermission.Should().BeTrue();

        Thread.Sleep(LongMs);

        _portal.Attempts.Should().BeEmpty();
        _backend.Invoking(b => b.Keyboard.KeyDown(VkA)).Should().Throw<DisplayUnavailableException>()
            .Which.Reason.Should().Be(PermissionRequired);
        _portal.Attempts.Should().BeEmpty();
    }

    [Fact]
    public void A_stored_permission_needs_no_dialog_after_a_restart()
    {
        OpenShared();
        string first = _portal.ValidToken!;
        Restart();

        ShouldBecome(Works); // before anybody connects
        _portal.Sessions.Should().ContainSingle();
        _seen = null;
        Connect();
        Until(() => _seen?.Pixels[0] == 7);

        _portal.Dialogs.Should().Be(1);
        _portal.Attempts.Should().Equal(null, first);

        // A permission works once, so the new one has to be used now.
        _portal.ValidToken.Should().NotBe(first);
        Restart();
        ShouldBecome(Works);
        Connect();
        Until(() => _portal.Sessions.Length == 3);
        _portal.Dialogs.Should().Be(1);
    }

    [Fact]
    public void A_permission_that_no_longer_works_is_corrected_and_asked_for_once()
    {
        OpenShared();
        Restart();
        ShouldBecome(Works);
        _portal.ValidToken = "revoked";

        Connect();
        Until(() => _portal.HasDialog);
        ShouldBecome(Wanted);
        _portal.AnswerRefuse();
        Thread.Sleep(LongMs);

        Status.Should().Be(Wanted);
        _portal.Dialogs.Should().Be(2);
        File.Exists(PermissionFile).Should().BeFalse();
    }

    [Fact]
    public void A_refused_dialog_returns_only_from_the_button_or_after_a_restart()
    {
        Open();
        Connect();
        Until(() => _portal.HasDialog);
        Status.Should().Be(Wanted);
        _portal.AnswerRefuse();
        Thread.Sleep(LongMs);
        Leave();
        Connect(); // another viewer
        Thread.Sleep(LongMs);
        _portal.Dialogs.Should().Be(1);
        Status.Should().Be(Wanted);

        _backend!.RequestPermission();
        Until(() => _portal.HasDialog);
        _portal.Dialogs.Should().Be(2);
        _portal.AnswerRefuse();

        Restart();
        Connect();
        Until(() => _portal.HasDialog);
        _portal.Dialogs.Should().Be(3);
    }

    [Fact]
    public void Sharing_ended_at_the_device_stays_ended()
    {
        OpenShared();

        _portal.Current.HasEnded = true;

        ShouldBecome(Wanted);
        Thread.Sleep(LongMs);
        Status.Should().Be(Wanted);
        _portal.Attempts.Should().ContainSingle();
        File.Exists(PermissionFile).Should().BeFalse();
    }

    [Fact]
    public void A_lock_that_ends_sharing_keeps_the_permission()
    {
        OpenShared();

        _portal.Current.HasEnded = true;
        Thread.Sleep(50); // the desktop says it a moment later
        _portal.Locked = true;
        ShouldBecome("no_picture/no_picture");
        Thread.Sleep(LongMs);
        File.Exists(PermissionFile).Should().BeTrue();
        _portal.Attempts.Should().ContainSingle("a locked desktop would refuse, as if a person had");

        _portal.Locked = false;
        Until(() => _portal.Sessions.Length == 2);
        ShouldBecome(Works);
        _portal.Dialogs.Should().Be(1);
    }

    [Fact]
    public void After_unlocking_the_permission_counts_again_also_without_a_viewer()
    {
        OpenShared();
        _portal.Locked = true;
        _portal.Current.HasEnded = true;
        ShouldBecome("no_picture/no_picture");
        Leave();

        _portal.Locked = false;

        ShouldBecome(Works);
        _portal.Attempts.Should().ContainSingle();
    }

    [Fact]
    public void Sharing_that_a_person_ended_just_before_the_app_closes_is_forgotten()
    {
        OpenShared();

        _portal.Current.HasEnded = true;
        Leave();
        _backend!.Dispose();

        File.Exists(PermissionFile).Should().BeFalse();
    }

    [Fact]
    public void The_button_stores_the_permission_and_leaves_sharing_closed()
    {
        Open();
        ShouldBecome(Wanted);
        _backend!.RequestPermission();
        Until(() => _portal.HasDialog);
        Status.Should().Be(Wanted);

        _portal.AnswerAllow();

        ShouldBecome(Works);
        Until(() => _portal.Current.Closed);
        Status.Should().Be(Works);
        File.Exists(PermissionFile).Should().BeTrue();
        if (!OperatingSystem.IsWindows())
            File.GetUnixFileMode(PermissionFile).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);

        _backend.RequestPermission(); // nothing is missing any more
        Thread.Sleep(LongMs);
        _portal.Attempts.Should().ContainSingle();
    }

    [Fact]
    public void Refusing_after_the_button_leaves_the_permission_required()
    {
        Open();
        ShouldBecome(Wanted);
        _backend!.RequestPermission();
        Until(() => _portal.HasDialog);
        _portal.AnswerRefuse();
        Thread.Sleep(LongMs);

        Status.Should().Be(Wanted);
        _portal.Dialogs.Should().Be(1);
    }

    [Fact]
    public void There_is_one_dialog_however_often_somebody_connects_or_presses_the_button()
    {
        Open();
        for (int i = 0; i < 3; i++)
        {
            Connect();
            Until(() => _portal.HasDialog);
            _backend!.RequestPermission();
            Thread.Sleep(700); // longer than sharing stays open without a viewer
            Leave();
        }
        _portal.Dialogs.Should().Be(1);

        _portal.AnswerRefuse();
        Thread.Sleep(LongMs);
        _portal.Dialogs.Should().Be(1);
    }

    [Fact]
    public void Control_that_was_not_allowed_is_told_apart_and_the_button_asks_for_it()
    {
        Open(GpuUnsupported, None); // the helper could control, but the person did not allow it
        Connect();
        Until(() => _portal.HasDialog);
        _portal.AnswerAllow(control: false);

        ShouldBecome("available/permission_required");
        Until(() => _seen != null);
        _backend!.Invoking(b => b.Mouse.MouseDown(0)).Should().Throw<DisplayUnavailableException>()
            .Which.Reason.Should().Be(PermissionRequired);
        _helper.Pointer.MouseDownCalls.Should().BeEmpty();
        Leave();
        Until(() => _portal.Current.Closed);
        Status.Should().Be("available/permission_required");

        _backend.RequestPermission();
        Until(() => _portal.HasDialog);
        _portal.AnswerAllow();
        ShouldBecome(Works);
    }

    [Fact]
    public void After_a_restart_the_helper_does_not_overrule_who_allowed_only_the_picture()
    {
        Open(GpuUnsupported, None);
        Connect();
        Until(() => _portal.HasDialog);
        _portal.AnswerAllow(control: false);
        ShouldBecome("available/permission_required");
        Leave();
        _backend!.Dispose();

        var backend = Open(NoPicture, None); // the monitor is dark, so nobody knows yet about the card

        Status.Should().Be("no_picture/permission_required");
        foreach (var use in new Action[]
                 {
                     () => backend.Keyboard.KeyDown(VkA), () => backend.Keyboard.TypeText("a"), () => backend.Mouse.MoveTo(1, 1, null),
                     () => backend.Mouse.MouseDown(0), () => backend.Mouse.Scroll(1), _gate.Require,
                 })
            use.Should().Throw<DisplayUnavailableException>().Which.Reason.Should().Be(PermissionRequired);
        _helper.Keys.KeyDownCalls.Should().BeEmpty();
        _helper.Pointer.MouseDownCalls.Should().BeEmpty();

        _helper.Become(None, None); // it can read the card, so it is the way that needs no permission
        ShouldBecome(Works);
        backend.Keyboard.Press(VkA, 0);
        _helper.Keys.KeyDownCalls.Should().ContainSingle();
        Until(() => !File.ReadAllText(PermissionFile).Contains("\"InsteadOfHelper\":true"));
        _backend.Dispose();
        Open(NoPicture, None); // so the next dark monitor can be woken
        Status.Should().Be("no_picture/available");
    }

    [Fact]
    public void A_helper_that_is_installed_after_the_picture_was_allowed_can_wake_a_dark_monitor()
    {
        Open(HelperMissing, HelperMissing);
        Connect();
        Until(() => _portal.HasDialog);
        _portal.AnswerAllow(control: false);
        ShouldBecome("available/permission_required");
        Leave();
        _backend!.Dispose();

        var backend = Open(NoPicture, None);

        Status.Should().Be("no_picture/available");
        backend.Mouse.MoveTo(1, 1, null);
        _helper.Pointer.MoveToCalls.Should().ContainSingle();
    }

    [Fact]
    public void Input_alone_keeps_sharing_open_that_is_not_remembered()
    {
        var backend = Open();
        Connect();
        Until(() => _portal.HasDialog);
        _portal.AnswerAllow(remember: false);
        ShouldBecome(Works);
        Leave();

        for (int i = 0; i < 12; i++)
        {
            backend.Keyboard.Press(VkA, 0);
            Thread.Sleep(100);
        }

        _portal.Current.Closed.Should().BeFalse();
    }

    [Fact]
    public void A_text_that_the_helper_types_stops_when_sharing_takes_over()
    {
        Open(None, None);
        _gate.IsClosed.Should().BeFalse();
        Connect();

        _helper.Become(GpuUnsupported, None);

        Until(() => _portal.HasDialog);
        _gate.IsClosed.Should().BeTrue();
        _portal.AnswerRefuse();
        _helper.Become(None, None);
        Until(() => !_gate.IsClosed);
    }

    [Fact]
    public void A_desktop_that_keeps_no_permission_asks_every_viewer()
    {
        Open();
        Connect();
        Until(() => _portal.HasDialog);
        _portal.AnswerAllow(remember: false);
        ShouldBecome(Works);
        Leave();

        ShouldBecome(Wanted);
        Connect();
        Until(() => _portal.HasDialog);
        _portal.Dialogs.Should().Be(2);
    }

    [Fact]
    public void Sharing_that_was_allowed_but_does_not_start_is_tried_again_without_a_dialog()
    {
        _portal.BreaksOnceAllowed = true;
        Open();
        Connect();
        Until(() => _portal.HasDialog);
        _portal.AnswerAllow();

        ShouldBecome("error/error");
        File.Exists(PermissionFile).Should().BeTrue();
        Until(() => _portal.Attempts.Length > 3);
        _portal.Attempts.Skip(1).Should().NotContainNulls();
        _log.Snapshot().Should().ContainSingle(line => line.Contains("cannot be started"));

        _portal.BreaksOnceAllowed = false;
        ShouldBecome(Works);
        _portal.Dialogs.Should().Be(1);
    }

    [Fact]
    public void Sharing_that_does_not_start_and_left_no_permission_does_not_ask_again_by_itself()
    {
        _portal.BreaksOnceAllowed = true;
        Open();
        Connect();
        Until(() => _portal.HasDialog);
        _portal.AnswerAllow(remember: false);
        Thread.Sleep(LongMs);

        Status.Should().Be(Wanted);
        _portal.Dialogs.Should().Be(1);
        _backend!.RequestPermission();
        Until(() => _portal.HasDialog);
    }

    [Fact]
    public void A_permission_that_arrives_while_the_helper_takes_over_is_kept()
    {
        OpenShared();
        Restart();
        ShouldBecome(Works);
        string sent = _portal.ValidToken!;
        var delay = _portal.Delay = new TaskCompletionSource();
        Connect();
        Until(() => _portal.Attempts.Length == 2);

        _helper.Become(None, None);
        Until(() => !_backend!.CanRequestPermission);
        delay.SetResult();

        Until(() => _portal.Current.Closed);
        string stored = File.ReadAllText(PermissionFile);
        stored.Should().Contain(_portal.ValidToken).And.NotContain(sent);
    }

    [Fact]
    public void A_stored_permission_survives_a_desktop_that_gives_up_without_asking()
    {
        OpenShared();
        Restart();
        ShouldBecome(Works);
        _portal.GivesUp = true;

        Connect();
        ShouldBecome("error/error");
        Until(() => _portal.Attempts.Length > 3);
        File.Exists(PermissionFile).Should().BeTrue();

        _portal.GivesUp = false;
        ShouldBecome(Works);
        _portal.Dialogs.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_dialog_that_ends_without_an_answer_does_not_return_by_itself(bool hadPermission)
    {
        if (hadPermission)
        {
            OpenShared();
            Restart();
            ShouldBecome(Works);
            _portal.ValidToken = "revoked";
        }
        else Open();
        Connect();
        Until(() => _portal.HasDialog);
        ShouldBecome(Wanted);
        int dialogs = _portal.Dialogs;

        _portal.EndDialog();
        Thread.Sleep(LongMs);

        Status.Should().Be(Wanted);
        _portal.Dialogs.Should().Be(dialogs);
    }

    // While sharing is open

    [Fact]
    public void Sharing_ends_soon_after_the_last_viewer_and_opens_for_the_next()
    {
        OpenShared();
        Leave();

        Until(() => _portal.Current.Closed);
        Status.Should().Be(Works);
        Connect();

        Until(() => _portal.Sessions.Length == 2);
        _portal.Dialogs.Should().Be(1);
    }

    [Fact]
    public void The_limits_that_people_notice_are_kept()
    {
        var times = new SharingTimes();

        times.Idle.Should().BeLessThan(9000);
        times.Dialog.Should().BeLessThan(4500);
    }

    [Fact]
    public void What_is_held_is_released_before_sharing_ends()
    {
        var backend = OpenShared();
        backend.Keyboard.KeyDown(VkShift);
        backend.Mouse.MouseDown(2);
        Leave();

        Until(() => _portal.Current.Closed);

        _portal.Current.Events.Should().Equal("key 42 down", "button 274 down", "key 42 up", "button 274 up", "closed");
        backend.Keyboard.KeyUp(VkShift); // the viewer's own release may come late, and opens nothing
        Thread.Sleep(LongMs);
        _portal.Sessions.Should().ContainSingle();
    }

    [Fact]
    public void Mouse_and_keyboard_do_the_same_as_through_the_helper()
    {
        var backend = OpenShared();

        backend.Mouse.MoveTo(50, 25, new PictureSize(100, 50)); // a picture sent at half its size
        backend.Mouse.Click(1, 0);
        backend.Mouse.Scroll(3);
        backend.Mouse.Scroll(-1000);
        backend.Keyboard.KeyDown(VkA);
        backend.Keyboard.KeyDown(VkA); // a repeated key is pressed once
        backend.Keyboard.KeyUp(VkA);
        backend.Keyboard.KeyUp(VkA);

        _portal.Current.Events.Should().Equal(
            "move 50.25 25.25", "button 273 down", "button 273 up", "wheel 3", "wheel -100", "key 30 down", "key 30 up");
    }

    [Fact]
    public void Without_a_monitor_size_positions_are_pixels_of_the_picture()
    {
        var backend = OpenShared();
        _portal.Current.Size = null;

        backend.Mouse.MoveTo(50, 25, new PictureSize(100, 50));

        _portal.Current.Events.Should().Equal("move 100.5 50.5");
    }

    [Fact]
    public void A_click_follows_a_changed_picture_size()
    {
        var backend = OpenShared();
        backend.Mouse.MoveTo(100, 50, new PictureSize(200, 100));

        _portal.Current.Pictures.Show(9, 400, 300);
        backend.Mouse.MouseDown(0);

        _portal.Current.Events.Should().Equal("move 50.25 25.25", FormattableString.Invariant($"move {200.5 / 4} {150.5 / 6}"), "button 272 down");
    }

    [Fact]
    public void Keys_that_switch_to_another_login_are_refused()
    {
        var backend = OpenShared();
        backend.Keyboard.KeyDown(VkControl);
        backend.Keyboard.KeyDown(VkAlt);

        for (int key = 0; key < 12; key++)
            backend.Invoking(b => b.Keyboard.KeyDown((ushort)(VkF1 + key))).Should().Throw<InvalidOperationException>()
                .WithMessage("*reserved*").Which.Should().NotBeOfType<DisplayUnavailableException>();

        _portal.Current.Events.Should().Equal("key 29 down", "key 56 down");
    }

    [Fact]
    public void Text_is_typed_by_the_desktop()
    {
        using var desktop = new FakeDesktop(_socket);
        var backend = OpenShared();

        backend.Keyboard.TypeText("Привіт");

        desktop.Typed.Should().Be("Привіт");
        desktop.TypingVersion = null; // another desktop than KDE
        backend.Invoking(b => b.Keyboard.TypeText("Привіт")).Should().Throw<DisplayUnavailableException>()
            .Which.Reason.Should().Be(UnsupportedSession);
    }

    [Fact]
    public void Text_presses_Shift_through_sharing_when_no_text_field_is_known()
    {
        using var desktop = new FakeDesktop(_socket) { TypingVersion = null };
        using var service = new FakeInputMethods(Path.Combine(_directory, "ibus")) { HasField = false };
        _inputMethods = service.Address;
        var backend = OpenShared();
        var shared = _portal.Current;
        var noticed = Task.Run(() =>
        {
            SpinWait.SpinUntil(() => shared.Events.Contains("key 42 up"), 5000);
            service.HasField = true;
        });

        backend.Keyboard.TypeText("Привіт");

        noticed.Wait(1000).Should().BeTrue();
        service.Typed.Should().Be("Привіт");
        service.Problems.Should().BeEmpty();
        shared.Events.Should().Equal("key 42 down", "key 42 up");
    }

    [Fact]
    public void Shift_that_the_viewer_holds_stays_down_while_text_looks_for_a_field()
    {
        using var desktop = new FakeDesktop(_socket) { TypingVersion = null };
        using var service = new FakeInputMethods(Path.Combine(_directory, "ibus")) { HasField = false };
        _inputMethods = service.Address;
        var backend = OpenShared();
        backend.Keyboard.KeyDown(VkShift);

        backend.Invoking(b => b.Keyboard.TypeText("a")).Should().Throw<DisplayUnavailableException>();

        _portal.Current.Events.Should().Equal("key 42 down");
    }

    [Fact]
    public void Input_alone_opens_sharing_with_the_stored_permission()
    {
        OpenShared();
        Restart();
        ShouldBecome(Works);

        _backend!.Keyboard.Press(VkA, 0);

        _portal.Sessions.Should().HaveCount(2);
        _portal.Current.Events.Should().Equal("key 30 down", "key 30 up");
        Until(() => _portal.Current.Closed);
    }

    [Fact]
    public void A_still_screen_stays_available()
    {
        OpenShared();

        Thread.Sleep(WatchedScreen.ReportAfterMs + 500);

        Status.Should().Be(Works);
    }

    [Fact]
    public void A_blanked_monitor_has_no_picture_and_returns_by_itself()
    {
        OpenShared();

        _power.IsAsleep = true;
        ShouldBecome("no_picture/available");
        _backend!.Mouse.MoveTo(1, 1, null); // wakes it
        _portal.Current.Events.Should().ContainSingle(e => e.StartsWith("move"));

        _power.IsAsleep = false;
        ShouldBecome(Works);
        _portal.Sessions.Should().ContainSingle();
    }

    [Fact]
    public void Another_user_in_front_leaves_nothing_to_see_or_control_until_they_are_gone()
    {
        OpenShared();

        _inFront = false;
        ShouldBecome("no_picture/no_picture");
        _portal.Current.Pictures.Show(8);
        Thread.Sleep(200);
        _seen!.Pixels[0].Should().Be(7);
        _backend!.Invoking(b => b.Keyboard.KeyDown(VkA)).Should().Throw<DisplayUnavailableException>();

        _inFront = true;
        ShouldBecome(Works);
        Until(() => _seen!.Pixels[0] == 8);
        _portal.Sessions.Should().ContainSingle();
    }

    [Fact]
    public void What_is_held_is_released_when_another_user_comes_to_the_front()
    {
        var backend = OpenShared();
        backend.Keyboard.KeyDown(VkShift);
        backend.Mouse.MouseDown(0);

        _inFront = false;

        ShouldBecome("no_picture/no_picture");
        Until(() => _portal.Current.Events.Length == 4);
        _portal.Current.Events.Should().Equal("key 42 down", "button 272 down", "key 42 up", "button 272 up");
        _inFront = true;
        ShouldBecome(Works);
        backend.Keyboard.KeyUp(VkShift); // the viewer's own release comes late
        backend.Keyboard.Press(VkA, 0);
        _portal.Current.Events.Skip(4).Should().Equal("key 30 down", "key 30 up");
    }

    [Fact]
    public void Nothing_is_clicked_before_the_size_of_the_picture_is_known()
    {
        var backend = OpenShared();
        _portal.Current.Size = null;
        _portal.Current.Pictures.Size = null;

        foreach (var use in new Action[] { () => backend.Mouse.MouseDown(0), () => backend.Mouse.Scroll(1) })
            use.Should().Throw<DisplayUnavailableException>().Which.Reason.Should().Be(NoPicture);

        _portal.Current.Events.Should().BeEmpty();
    }

    [Fact]
    public void Input_alone_opens_sharing_again_after_a_failure()
    {
        OpenShared();
        Restart();
        ShouldBecome(Works);
        _portal.Broken = true;
        _backend!.Invoking(b => b.Keyboard.KeyDown(VkA)).Should().Throw<DisplayUnavailableException>();
        ShouldBecome("error/error");
        Thread.Sleep(LongMs); // the last input is long ago
        _portal.Broken = false;

        _backend.Invoking(b => b.Keyboard.KeyDown(VkA)).Should().Throw<DisplayUnavailableException>();

        Until(() => _backend.InputStatus.IsAvailable);
        _portal.Dialogs.Should().Be(1);
    }

    [Fact]
    public void Sharing_that_breaks_is_opened_again_without_a_dialog()
    {
        OpenShared();

        _portal.Current.HasFailed = true;

        Until(() => _portal.Sessions.Length == 2);
        ShouldBecome(Works);
        _portal.Dialogs.Should().Be(1);
    }

    [Fact]
    public void Sharing_that_cannot_start_is_an_error_until_it_can()
    {
        OpenShared();
        Restart();
        ShouldBecome(Works);
        _portal.Broken = true;

        Connect();
        ShouldBecome("error/error");
        Until(() => _portal.Attempts.Length > 4);
        _log.Snapshot().Should().ContainSingle(line => line.Contains("cannot be started"));

        _portal.Broken = false;
        ShouldBecome(Works);
    }

    [Fact]
    public void A_monitor_that_was_dark_from_the_start_has_no_picture()
    {
        _portal.StartsWithoutPicture = true;
        Open();
        Connect();
        Until(() => _portal.HasDialog);
        _portal.AnswerAllow();

        ShouldBecome("no_picture/available");
        _backend!.Mouse.MoveTo(1, 1, null);
        _portal.Current.Pictures.Show(5);
        ShouldBecome(Works);
    }

    [Fact]
    public void Closing_the_app_ends_sharing_and_the_dialog()
    {
        var backend = OpenShared();
        backend.Keyboard.KeyDown(VkShift);
        backend.Dispose();
        _portal.Current.Events.Should().Equal("key 42 down", "key 42 up", "closed");

        File.Delete(PermissionFile);
        Leave();
        Open();
        Connect();
        Until(() => _portal.HasDialog);
        var closing = Stopwatch.StartNew();
        _backend!.Dispose();
        _portal.HasDialog.Should().BeFalse();
        closing.ElapsedMilliseconds.Should().BeLessThan(1500);
    }

    [Fact]
    public void Changes_are_announced()
    {
        var backend = Open();
        var reports = new System.Collections.Concurrent.ConcurrentQueue<string>();
        backend.StatusChanged += () => reports.Enqueue(Status);
        Until(() => reports.LastOrDefault() == Wanted);

        backend.RequestPermission();
        Until(() => _portal.HasDialog);
        _portal.AnswerAllow();

        Until(() => reports.LastOrDefault() == Works);
        reports.Should().Equal(Wanted, Works);
    }
}
