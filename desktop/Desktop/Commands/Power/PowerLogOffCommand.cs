using System.Threading.Tasks;
using Desktop.Services.Interfaces;

namespace Desktop.Commands.Power;

/// <summary>
/// Logs off the current user. Answers once the system accepted or refused.
/// </summary>
public class PowerLogOffCommand : IAppCommand
{
    private readonly IPowerService _power;

    public PowerLogOffCommand(IPowerService power)
    {
        _power = power;
    }

    public async Task<object?> ExecuteAsync()
    {
        await _power.LogOffAsync();
        return null;
    }
}
