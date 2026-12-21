using System.Threading.Tasks;
using Desktop.Services.Interfaces;

namespace Desktop.Commands.Power;

/// <summary>
/// Puts the machine to sleep. Fire-and-forget -- no response sent on success.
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
        if (!_power.IsOperationSupported("sleep"))
            return new { error = "Sleep is not supported on this platform" };

        await _power.SleepAsync();
        return null;
    }
}
