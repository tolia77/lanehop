using System;
using System.Threading.Tasks;

namespace Desktop.Services.Interfaces;

/// <summary>
/// Shutdown, restart, sleep, hibernate, log-off and lock. Each call ends when the system has accepted
/// the request, which can take as long as a password question on the device's screen stays open.
/// </summary>
/// <exception cref="InvalidOperationException">
/// Thrown by every method when the system refuses; the message is fit for the user.
/// </exception>
public interface IPowerService
{
    Task ShutdownAsync();
    Task RestartAsync();

    /// <summary>Only sleeps: a machine that cannot sleep reports that and does not hibernate.</summary>
    Task SleepAsync();

    Task HibernateAsync();

    /// <summary>Ends the desktop session being controlled, and no other session of the user.</summary>
    Task LogOffAsync();

    Task LockAsync();
}
