using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Desktop.Services;
using Desktop.Services.Interfaces;

namespace Desktop.Platform.Windows;

/// <summary>Power management through shutdown.exe and, for lock, sleep and hibernate, the system itself.</summary>
internal sealed class WindowsPowerService : IPowerService
{
    private readonly LogService _log;
    private readonly Func<string, Task<int>> _shutdown;
    private readonly Func<int> _lock;
    private readonly Func<bool, int> _suspend;

    /// <remarks>
    /// Everything but the log is a test seam; production passes only the log. Each returns a system
    /// error code, 0 for success.
    /// </remarks>
    public WindowsPowerService(
        LogService log,
        Func<string, Task<int>>? shutdown = null,
        Func<int>? lockScreen = null,
        Func<bool, int>? suspend = null)
    {
        _log = log;
        _shutdown = shutdown ?? RunShutdownAsync;
        _lock = lockScreen ?? LockScreen;
        _suspend = suspend ?? Suspend;
    }

    public Task ShutdownAsync() => RunAsync("shut down", "/s /t 0");

    public Task RestartAsync() => RunAsync("restart", "/r /t 0");

    public Task LogOffAsync() => RunAsync("log off", "/l");

    public Task LockAsync() => Call("lock", _lock);

    // Both end when the PC is awake again.
    public Task SleepAsync() => Call("sleep", () => _suspend(false));

    public Task HibernateAsync() => Call("hibernate", () => _suspend(true));

    private async Task RunAsync(string action, string arguments)
    {
        _log.Info($"PowerService: {action}");
        int error;
        try
        {
            error = await _shutdown(arguments);
        }
        catch (Exception ex)
        {
            throw Failure(action, $"shutdown.exe: {ProcessService.Reason(ex)}", ex);
        }

        ThrowIfRefused(action, error);
    }

    private Task Call(string action, Func<int> call)
    {
        _log.Info($"PowerService: {action}");
        return Task.Run(() => ThrowIfRefused(action, call()));
    }

    private static void ThrowIfRefused(string action, int error)
    {
        if (error != 0) throw Failure(action, $"{new Win32Exception(error).Message} (error {error})");
    }

    private static InvalidOperationException Failure(string action, string reason, Exception? cause = null) =>
        new($"Could not {action}: {reason}", cause);

    /// <summary>Its exit code is the system's error code.</summary>
    private static async Task<int> RunShutdownAsync(string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("shutdown", arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("did not start");

        await process.WaitForExitAsync();
        return process.ExitCode;
    }

    private static int LockScreen() => LockWorkStation() ? 0 : LastError();

    private static int Suspend(bool hibernate)
    {
        // Asked first, so that Windows cannot choose the other state when this one is off.
        if (!(hibernate ? IsPwrHibernateAllowed() : IsPwrSuspendAllowed())) return ERROR_NOT_SUPPORTED;
        return SetSuspendState(hibernate, force: false, wakeupEventsDisabled: false) ? 0 : LastError();
    }

    // A refusal must never look like a success, even if Windows gives no code for it.
    private static int LastError() => Marshal.GetLastWin32Error() is var error and not 0 ? error : ERROR_GEN_FAILURE;

    private const int ERROR_GEN_FAILURE = 31;
    private const int ERROR_NOT_SUPPORTED = 50;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockWorkStation();

    // These use BOOLEAN, which is one byte.
    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SetSuspendState(
        [MarshalAs(UnmanagedType.U1)] bool hibernate,
        [MarshalAs(UnmanagedType.U1)] bool force,
        [MarshalAs(UnmanagedType.U1)] bool wakeupEventsDisabled);

    [DllImport("powrprof.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool IsPwrSuspendAllowed();

    [DllImport("powrprof.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool IsPwrHibernateAllowed();
}
