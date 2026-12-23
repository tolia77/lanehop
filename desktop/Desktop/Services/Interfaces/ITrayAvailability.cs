using System.Threading.Tasks;

namespace Desktop.Services.Interfaces;

/// <summary>Whether this desktop shows tray icons. Some do not, and a hidden window is then unreachable.</summary>
public interface ITrayAvailability
{
    /// <summary>
    /// True as soon as there is a tray; false when none appears within a few seconds, or when that
    /// cannot be found out. Never throws.
    /// </summary>
    Task<bool> WaitForTrayAsync();
}
