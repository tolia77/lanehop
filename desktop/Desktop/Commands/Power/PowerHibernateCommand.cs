using System.Threading.Tasks;
using Desktop.Services.Interfaces;

namespace Desktop.Commands.Power;

/// <summary>
/// Hibernates the machine. Answers once the system accepted or refused.
/// </summary>
public class PowerHibernateCommand : IAppCommand
{
    private readonly IPowerService _power;

    public PowerHibernateCommand(IPowerService power)
    {
        _power = power;
    }

    public async Task<object?> ExecuteAsync()
    {
        await _power.HibernateAsync();
        return null;
    }
}
