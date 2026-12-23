using System.Threading.Tasks;
using Desktop.Services.Interfaces;

namespace Desktop.Platform.Windows;

/// <summary>Windows always has a tray.</summary>
public sealed class WindowsTrayAvailability : ITrayAvailability
{
    public Task<bool> WaitForTrayAsync() => Task.FromResult(true);
}
