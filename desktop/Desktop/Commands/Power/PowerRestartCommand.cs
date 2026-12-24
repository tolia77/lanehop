using System.Threading.Tasks;
using Desktop.Services.Interfaces;

namespace Desktop.Commands.Power;

/// <summary>
/// Restarts the machine. Answers once the system accepted or refused.
/// </summary>
public class PowerRestartCommand : IAppCommand
{
    private readonly IPowerService _power;

    public PowerRestartCommand(IPowerService power)
    {
        _power = power;
    }

    public async Task<object?> ExecuteAsync()
    {
        await _power.RestartAsync();
        return null;
    }
}
