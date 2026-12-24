using System.ComponentModel;
using Desktop.Platform.Windows;
using Desktop.Tests.Services.Display;
using FluentAssertions;

namespace Desktop.Tests.Platform.Windows;

public class WindowsPowerServiceTests
{
    private readonly List<string> _calls = [];
    private int _error;

    private WindowsPowerService Service() => new(
        TestLog.Create(),
        arguments => Task.FromResult(Answer($"shutdown {arguments}")),
        () => Answer("lock"),
        hibernate => Answer(hibernate ? "hibernate" : "sleep"));

    private int Answer(string call)
    {
        _calls.Add(call);
        return _error;
    }

    private static Task CallAsync(WindowsPowerService power, string action) => action switch
    {
        "shut down" => power.ShutdownAsync(),
        "restart" => power.RestartAsync(),
        "sleep" => power.SleepAsync(),
        "hibernate" => power.HibernateAsync(),
        "log off" => power.LogOffAsync(),
        "lock" => power.LockAsync(),
        _ => throw new ArgumentOutOfRangeException(nameof(action)),
    };

    [Theory]
    [InlineData("shut down", "shutdown /s /t 0")]
    [InlineData("restart", "shutdown /r /t 0")]
    [InlineData("log off", "shutdown /l")]
    [InlineData("lock", "lock")]
    [InlineData("sleep", "sleep")]
    [InlineData("hibernate", "hibernate")]
    public async Task A_request_succeeds_or_reports_the_systems_reason(string action, string call)
    {
        await CallAsync(Service(), action);

        _error = 50;
        (await Service().Invoking(power => CallAsync(power, action)).Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Be($"Could not {action}: {new Win32Exception(50).Message} (error 50)");

        // A refused sleep is not followed by anything else, such as hibernating.
        _calls.Should().Equal(call, call);
    }

    [Fact]
    public async Task A_missing_tool_is_reported()
    {
        var service = new WindowsPowerService(TestLog.Create(), _ => throw new Win32Exception(2, "long text"));
        await service.Invoking(power => power.ShutdownAsync()).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"Could not shut down: shutdown.exe: {new Win32Exception(2).Message}");
    }
}
