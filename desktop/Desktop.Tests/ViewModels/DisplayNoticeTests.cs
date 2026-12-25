using Desktop.Commands;
using Desktop.Host;
using Desktop.Models;
using Desktop.Services;
using Desktop.Services.Clipboard;
using Desktop.Services.Display;
using Desktop.Services.Files;
using Desktop.Services.Interfaces;
using Desktop.Tests.Clipboard;
using Desktop.Tests.Commands.Fakes;
using Desktop.Tests.Services.Display;
using Desktop.ViewModels;
using Desktop.WebSocket;
using FluentAssertions;

namespace Desktop.Tests.ViewModels;

/// <summary>The dashboard says why the screen or input is unavailable, and nothing when both work.</summary>
public sealed class DisplayNoticeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("desktop-tests-").FullName;
    private readonly LogService _log = TestLog.Create();
    private readonly FakeSystemInfo _systemInfo = new();
    private readonly AuthService _auth;

    public DisplayNoticeTests()
    {
        _auth = new AuthService(new ApiClient("http://localhost", _log), new NoTokens(), _log, _systemInfo);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private DashboardViewModel Dashboard(IDisplayBackend display) =>
        new(_systemInfo, _auth, _log, display, runOnUiThread: action => action());

    [Fact]
    public void No_card_when_both_parts_work()
    {
        using var dashboard = Dashboard(new ChangingDisplay());

        dashboard.HasDisplayNotice.Should().BeFalse();
        dashboard.DisplayNoticeTitle.Should().BeNull();
        dashboard.DisplayNoticeReason.Should().BeNull();
    }

    [Fact]
    public void An_unsupported_session_names_no_display_system()
    {
        using var dashboard = Dashboard(new UnavailableDisplayBackend(UnavailableReason.UnsupportedSession));

        dashboard.HasDisplayNotice.Should().BeTrue();
        dashboard.DisplayNoticeTitle.Should().Be("This screen can't be viewed or controlled remotely");
        dashboard.DisplayNoticeReason.Should().Contain("not supported yet").And.NotContain("Wayland");
    }

    [Fact]
    public void Screen_alone_does_not_claim_control_is_lost()
    {
        var display = new ChangingDisplay();
        display.Change(screen: CapabilityStatus.Unavailable(UnavailableReason.Error));
        using var dashboard = Dashboard(display);

        dashboard.DisplayNoticeTitle.Should().Be("This screen can't be viewed remotely");
    }

    [Fact]
    public void A_missing_picture_gets_no_card()
    {
        var display = new ChangingDisplay();
        display.Change(screen: CapabilityStatus.Unavailable(UnavailableReason.NoPicture));
        using var dashboard = Dashboard(display);

        dashboard.HasDisplayNotice.Should().BeFalse();

        display.Change(input: CapabilityStatus.Unavailable(UnavailableReason.Error));
        dashboard.DisplayNoticeTitle.Should().Contain("mouse and keyboard").And.NotContain("screen");
    }

    [Fact]
    public void Input_alone_gets_its_own_title()
    {
        var display = new ChangingDisplay();
        display.Change(input: CapabilityStatus.Unavailable(UnavailableReason.Error));
        using var dashboard = Dashboard(display);

        dashboard.HasDisplayNotice.Should().BeTrue();
        dashboard.DisplayNoticeTitle.Should().Contain("mouse and keyboard").And.NotContain("screen");
        dashboard.DisplayNoticeReason.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void Input_that_is_away_with_the_picture_gets_no_notice()
    {
        var away = CapabilityStatus.Unavailable(UnavailableReason.NoPicture);

        DisplayStatusText.Describe(away, away).Should().BeNull();
        DisplayStatusText.Describe(CapabilityStatus.Available, away).Should().BeNull();
    }

    [Fact]
    public void Each_reason_has_its_own_text()
    {
        var texts = new[]
            {
                UnavailableReason.UnsupportedSession,
                UnavailableReason.NoDisplay,
                UnavailableReason.HelperMissing,
                UnavailableReason.GpuUnsupported,
                UnavailableReason.PermissionRequired,
                UnavailableReason.Error,
            }
            .Select(r => DisplayStatusText.Describe(CapabilityStatus.Unavailable(r), CapabilityStatus.Available)!.Value.Reason);

        texts.Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData(UnavailableReason.PermissionRequired, UnavailableReason.PermissionRequired, true, true)]
    [InlineData(UnavailableReason.None, UnavailableReason.PermissionRequired, true, true)]
    [InlineData(UnavailableReason.PermissionRequired, UnavailableReason.PermissionRequired, false, false)]
    [InlineData(UnavailableReason.HelperMissing, UnavailableReason.HelperMissing, true, false)]
    public void The_button_is_there_only_while_a_permission_is_missing(
        UnavailableReason screen, UnavailableReason input, bool canRequest, bool shown)
    {
        static CapabilityStatus Status(UnavailableReason reason) =>
            reason == UnavailableReason.None ? CapabilityStatus.Available : CapabilityStatus.Unavailable(reason);
        var display = new ChangingDisplay { CanRequestPermission = canRequest };
        using var dashboard = Dashboard(display);
        dashboard.CanRequestPermission.Should().BeFalse();

        display.Change(Status(screen), Status(input));
        dashboard.HasDisplayNotice.Should().BeTrue();
        dashboard.CanRequestPermission.Should().Be(shown);

        dashboard.RequestPermissionCommand.Execute(null);
        display.PermissionRequests.Should().Be(1);

        display.Change(CapabilityStatus.Available, CapabilityStatus.Available);
        dashboard.CanRequestPermission.Should().BeFalse();
    }

    [Fact]
    public void The_card_follows_changes()
    {
        var display = new ChangingDisplay();
        using var dashboard = Dashboard(display);
        var changed = new List<string?>();
        dashboard.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        display.Change(screen: CapabilityStatus.Unavailable(UnavailableReason.NoDisplay));
        dashboard.HasDisplayNotice.Should().BeTrue();
        changed.Should().Contain(nameof(DashboardViewModel.HasDisplayNotice));

        display.Change(screen: CapabilityStatus.Available);
        dashboard.HasDisplayNotice.Should().BeFalse();
    }

    [Fact]
    public void Tearing_down_the_main_view_model_stops_listening()
    {
        var display = new ChangingDisplay();
        using var allowlist = new AllowlistService(_log, Path.Combine(_dir, "allowlist.json"));
        using var webSocket = new WebSocketClient(
            _log, "ws://localhost", () => Task.FromResult<string?>(null), () => Task.FromResult(false));
        using var dispatcher = new CommandDispatcher(
            new CommandJsonParser(), _log, _ => Task.CompletedTask, new FakeTerminalService(),
            new ProcessService(_log), new FakePowerService(), display.Keyboard, display.Mouse,
            new InputStateTracker(_log), allowlist, new ChangingDisplay());
        var host = new DeviceHost(
            _auth, webSocket, dispatcher, new FakeTerminalService(), new InputStateTracker(_log),
            new ChangingDisplay(), new FakeClipboard(), _log);
        var main = new MainViewModel(
            _auth, host, Dashboard(display),
            new SettingsViewModel(new NoAutoStart(), _auth, _log, allowlist,
                new ClipboardSettingsStore(Path.Combine(_dir, "clipboard.json"))),
            new LogsViewModel(_log));
        display.Listeners.Should().Be(1);

        main.Dispose();

        display.Listeners.Should().Be(0);
    }

    private sealed class FakeSystemInfo : ISystemInfoService
    {
        public string GetPlatformName() => "linux";
        public string GetPlatformVersion() => "1";
        public string GetMachineName() => "machine";
        public string GetLocalIpAddress() => "127.0.0.1";
    }

    private sealed class NoAutoStart : IAutoStartService
    {
        public bool IsEnabled() => false;
        public void Enable() { }
        public void Disable() { }
    }

    private sealed class NoTokens : ITokenStorageService
    {
        public void Save(TokenData data) { }
        public TokenData? Load() => null;
        public void Clear() { }
        public string? GetAccessToken() => null;
        public string? GetRefreshToken() => null;
        public string? GetDeviceId() => null;
        public string? GetUserId() => null;
    }
}
