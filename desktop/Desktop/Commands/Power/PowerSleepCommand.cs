using System.Threading.Tasks;
using Desktop.Services.Interfaces;

namespace Desktop.Commands.Power;

/// <summary>
/// Puts the machine to sleep. Answers once the system accepted or refused.
/// </summary>
public class PowerSleepCommand : IAppCommand
{
    private readonly IPowerService _power;

    public PowerSleepCommand(IPowerService power)
    {
        _power = power;
    }

    public async Task<object?> ExecuteAsync()
    {
        await _power.SleepAsync();
        return null;
    }
}
