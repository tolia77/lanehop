using System.Threading.Tasks;
using Desktop.Services.Interfaces;

namespace Desktop.Commands.Power;

/// <summary>
/// Locks the workstation. Answers once the system accepted or refused.
/// </summary>
public class PowerLockCommand : IAppCommand
{
    private readonly IPowerService _power;

    public PowerLockCommand(IPowerService power)
    {
        _power = power;
    }

    public async Task<object?> ExecuteAsync()
    {
        await _power.LockAsync();
        return null;
    }
}
