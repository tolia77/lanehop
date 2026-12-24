using System.ComponentModel;
using Desktop.Platform.Linux;
using Desktop.Services.Interfaces;
using Desktop.Tests.Services.Display;
using FluentAssertions;

namespace Desktop.Tests.Platform.Linux;

/// <summary>Scripts what systemctl and loginctl answer, and records what they are asked.</summary>
public class LinuxPowerServiceTests
{
    private const string Desktop5 = "Name=anna\nType=x11\nClass=user\nState=active\nSeat=seat0\nRemote=no\n";
    private const string Ssh7 = "Name=anna\nType=tty\nClass=user\nState=active\nSeat=\nRemote=yes\n";
    private const string Console3 = "Name=anna\nType=tty\nClass=user\nState=active\nSeat=seat0\nRemote=no\n";

    private readonly Dictionary<string, string> _sessions = new() { ["5"] = Desktop5, ["7"] = Ssh7, ["3"] = Console3 };
    private readonly List<string> _requests = [];
    private string _display = "5";
    private string? _ownSession;
    private string? _x11Display;
    private Func<string, ToolResult> _answer = _ => new ToolResult(0);
    private Func<int, bool> _isLocked = check => check > 1;
    private int _lockChecks;
    private int _appEnds;

    private LinuxPowerService Service() => new(
        TestLog.Create(), (tool, arguments) => Task.FromResult(Run($"{tool} {string.Join(' ', arguments)}")),
        name => name switch { "XDG_SESSION_ID" => _ownSession, "DISPLAY" => _x11Display, _ => null }, "anna", TimeSpan.Zero, () => _appEnds++);

    private ToolResult Run(string line)
    {
        if (line == "loginctl show-user anna -p Display --value") return new ToolResult(0, _display + "\n");
        if (line.EndsWith(" -p LockedHint --value")) return new ToolResult(0, _isLocked(++_lockChecks) ? "yes\n" : "no\n");
        if (line.StartsWith("loginctl show-session "))
        {
            return _sessions.TryGetValue(line.Split(' ')[2], out var properties)
                ? new ToolResult(0, properties)
                : new ToolResult(1, "", "No session known\n");
        }

        _requests.Add(line);
        return _answer(line);
    }

    private static Task CallAsync(IPowerService power, string action) => action switch
    {
        "shut down" => power.ShutdownAsync(),
        "restart" => power.RestartAsync(),
        "sleep" => power.SleepAsync(),
        "hibernate" => power.HibernateAsync(),
        "log off" => power.LogOffAsync(),
        "lock" => power.LockAsync(),
        _ => throw new ArgumentOutOfRangeException(nameof(action)),
    };

    private async Task FailsAsync(string action, string message) =>
        (await Service().Invoking(power => CallAsync(power, action)).Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Be(message);

    public static TheoryData<string, string> Requests => new()
    {
        { "shut down", "systemctl poweroff" },
        { "restart", "systemctl reboot" },
        { "sleep", "systemctl suspend" },
        { "hibernate", "systemctl hibernate" },
        { "log off", "loginctl terminate-session 5" },
        { "lock", "loginctl lock-session 5" },
    };

    [Theory, MemberData(nameof(Requests))]
    public async Task An_accepted_request_succeeds(string action, string request)
    {
        await CallAsync(Service(), action);
        _requests.Should().Equal(request);
        // It may run outside the session, where nothing else ends it.
        _appEnds.Should().Be(action == "log off" ? 1 : 0);
    }

    [Theory, MemberData(nameof(Requests))]
    public async Task A_refusal_is_reported_with_the_systems_reason(string action, string request)
    {
        _answer = _ => new ToolResult(1, "", "Call failed: not supported\n\nSee the log.\n");
        await FailsAsync(action, $"Could not {action}: Call failed: not supported See the log.");
        _requests.Should().Equal(request);
        _appEnds.Should().Be(0);
    }

    [Theory, MemberData(nameof(Requests))]
    public async Task A_refusal_without_a_text_is_reported_with_the_exit_code(string action, string request)
    {
        _answer = _ => new ToolResult(4);
        await FailsAsync(action, $"Could not {action}: {request.Split(' ')[0]} ended with exit code 4");
    }

    [Theory, MemberData(nameof(Requests))]
    public async Task A_missing_tool_is_reported(string action, string request)
    {
        _answer = _ => throw new Win32Exception(2, "An error occurred trying to start process");
        await FailsAsync(action, $"Could not {action}: {request.Split(' ')[0]}: {new Win32Exception(2).Message}");
    }

    [Fact]
    public async Task The_answer_waits_while_the_system_asks_for_a_password()
    {
        var question = new TaskCompletionSource<ToolResult>();
        var service = new LinuxPowerService(TestLog.Create(), (_, _) => question.Task);

        var call = service.ShutdownAsync();
        call.IsCompleted.Should().BeFalse();

        question.SetResult(new ToolResult(1, "", "Access denied"));
        await service.Invoking(_ => call).Should().ThrowAsync<InvalidOperationException>().WithMessage("*Access denied");
    }

    [Theory]
    [InlineData("shut down", true)]
    [InlineData("restart", true)]
    [InlineData("log off", true)]
    [InlineData("sleep", false)]
    public async Task A_tool_ended_by_the_accepted_request_is_no_failure(string action, bool succeeds)
    {
        _answer = _ => new ToolResult(143);
        if (succeeds) await CallAsync(Service(), action);
        else await FailsAsync(action, $"Could not {action}: systemctl ended with exit code 143");
    }

    [Fact]
    public async Task A_lock_that_the_desktop_does_not_confirm_is_reported()
    {
        _isLocked = _ => false;
        await FailsAsync("lock", "Could not lock: the device did not confirm that it locked");
        _requests.Should().Equal("loginctl lock-session 5");
    }

    [Fact]
    public async Task A_lock_may_be_confirmed_late()
    {
        _isLocked = check => check == 20;
        await Service().LockAsync();
    }

    [Fact]
    public async Task A_locked_desktop_is_left_alone()
    {
        _isLocked = _ => true;
        await Service().LockAsync();
        _requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("7")] // started over SSH
    [InlineData("99")] // a session that is gone
    public async Task Without_a_desktop_session_of_its_own_the_app_uses_the_users(string? ownSession)
    {
        _ownSession = ownSession;
        await Service().LogOffAsync();
        _requests.Should().Equal("loginctl terminate-session 5");
    }

    [Fact]
    public async Task The_apps_own_desktop_session_goes_first()
    {
        _sessions["9"] = Desktop5.Replace("x11", "wayland");
        _ownSession = "9";
        await Service().LogOffAsync();
        _requests.Should().Equal("loginctl terminate-session 9");
    }

    [Theory]
    [InlineData("")]
    [InlineData("7")] // logind names a text session when there is no other
    [InlineData("greeter")]
    [InlineData("other")]
    [InlineData("closing")]
    public async Task Without_a_desktop_no_session_is_touched(string display)
    {
        _sessions["greeter"] = Desktop5.Replace("Class=user", "Class=greeter");
        _sessions["other"] = Desktop5.Replace("anna", "boris");
        _sessions["closing"] = Desktop5.Replace("active", "closing");
        _display = display;

        await FailsAsync("log off", "Could not log off: anna has no desktop session");
        await FailsAsync("lock", "Could not lock: anna has no desktop session");
        _requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("3", "7")]
    [InlineData(null, "3")]
    [InlineData("7", "3")]
    public async Task A_desktop_started_with_startx_is_found(string? ownSession, string display)
    {
        (_ownSession, _display, _x11Display) = (ownSession, display, ":0");
        await Service().LockAsync();
        await Service().LogOffAsync();
        _requests.Should().Equal("loginctl lock-session 3", "loginctl terminate-session 3");
    }

    [Theory]
    [InlineData("3", "5")]
    [InlineData("5", "3")]
    public async Task A_graphical_session_wins_over_a_text_one_at_the_seat(string ownSession, string display)
    {
        (_ownSession, _display, _x11Display) = (ownSession, display, ":0");
        await Service().LogOffAsync();
        _requests.Should().Equal("loginctl terminate-session 5");
    }

    [Theory]
    [InlineData("3", null)] // a console login without a desktop
    [InlineData("3", "localhost:10.0")] // the same, seen from an app that uses X forwarding over SSH
    [InlineData("7", "localhost:10.0")] // SSH with X forwarding
    [InlineData("7", ":0")]
    public async Task A_text_session_that_is_no_desktop_is_not_touched(string session, string? x11Display)
    {
        (_ownSession, _display, _x11Display) = (session, session, x11Display);
        await FailsAsync("log off", "Could not log off: anna has no desktop session");
        await FailsAsync("lock", "Could not lock: anna has no desktop session");
        _requests.Should().BeEmpty();
    }
}
