using System.Threading.Tasks;
using Desktop.Services.Interfaces;

namespace Desktop.Commands.Power;

/// <summary>
/// Shuts down the machine. Answers once the system accepted or refused.
/// </summary>
public class PowerShutdownCommand : IAppCommand
{
    private readonly IPowerService _power;

    public PowerShutdownCommand(IPowerService power)
    {
        _power = power;
    }

    public async Task<object?> ExecuteAsync()
    {
        await _power.ShutdownAsync();
        return null;
    }
}
