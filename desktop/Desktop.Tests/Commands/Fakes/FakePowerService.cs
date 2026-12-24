using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Desktop.Services.Interfaces;

namespace Desktop.Tests.Commands.Fakes;

/// <summary>
/// Hand-rolled fake IPowerService that records which power method fired.
/// No Moq — tests use hand-rolled fakes rather than a mocking dependency.
/// </summary>
public class FakePowerService : IPowerService
{
    public List<string> Calls { get; } = new();

    /// <summary>What the system answers; by default it accepts.</summary>
    public Func<Task> Answer { get; set; } = () => Task.CompletedTask;

    public Task ShutdownAsync() => CallAsync("shutdown");

    public Task RestartAsync() => CallAsync("restart");

    public Task SleepAsync() => CallAsync("sleep");

    public Task HibernateAsync() => CallAsync("hibernate");

    public Task LogOffAsync() => CallAsync("logOff");

    public Task LockAsync() => CallAsync("lock");

    private Task CallAsync(string call)
    {
        Calls.Add(call);
        return Answer();
    }
}
