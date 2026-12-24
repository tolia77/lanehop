using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Desktop.Services;
using Desktop.Services.Interfaces;

namespace Desktop.Platform.Linux;

internal readonly record struct ToolResult(int ExitCode, string Output = "", string Error = "");

/// <summary>Power management through systemctl and loginctl, which report why the system refuses.</summary>
internal sealed class LinuxPowerService : IPowerService
{
    private const int LockChecks = 25;
    private static readonly TimeSpan DefaultLockCheckInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan AnswerTime = TimeSpan.FromSeconds(1);

    // How .NET reports a tool that was ended by SIGTERM.
    private const int EndedBySigterm = 128 + SIGTERM;
    private const int SIGTERM = 15;

    private readonly LogService _log;
    private readonly Func<string, string[], Task<ToolResult>> _run;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly string _user;
    private readonly TimeSpan _lockCheckInterval;
    private readonly Action _endApp;

    /// <remarks>Everything but the log is a test seam; production passes only the log.</remarks>
    public LinuxPowerService(
        LogService log,
        Func<string, string[], Task<ToolResult>>? run = null,
        Func<string, string?>? getEnvironmentVariable = null,
        string? user = null,
        TimeSpan? lockCheckInterval = null,
        Action? endApp = null)
    {
        _log = log;
        _run = run ?? RunToolAsync;
        _getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        _user = user ?? Environment.UserName;
        _lockCheckInterval = lockCheckInterval ?? DefaultLockCheckInterval;
        _endApp = endApp ?? EndAppSoon;
    }

    public Task ShutdownAsync() => EndAsync("shut down", "systemctl", "poweroff");

    public Task RestartAsync() => EndAsync("restart", "systemctl", "reboot");

    public Task SleepAsync() => SuspendAsync("sleep", "suspend");

    public Task HibernateAsync() => SuspendAsync("hibernate", "hibernate");

    public async Task LogOffAsync()
    {
        const string action = "log off";
        var session = await FindDesktopSessionAsync(action);
        await EndAsync(action, "loginctl", "terminate-session", session);
        _endApp();
    }

    public async Task LockAsync()
    {
        const string action = "lock";
        var session = await FindDesktopSessionAsync(action);
        if (await IsLockedAsync(action, session)) return;

        _log.Info($"PowerService: {action}, session {session}");
        // Accepted even when the desktop has nothing that locks it.
        await RunAsync(action, "loginctl", "lock-session", session);
        for (var check = 0; check < LockChecks; check++)
        {
            await Task.Delay(_lockCheckInterval);
            if (await IsLockedAsync(action, session)) return;
        }

        throw Failure(action, "the device did not confirm that it locked");
    }

    /// <summary>
    /// The app can run outside the session it ended, where nothing stops it while the user stays signed
    /// in over SSH. It would then block the copy that the next sign-in starts.
    /// </summary>
    private static void EndAppSoon() => _ = Task.Run(async () =>
    {
        await Task.Delay(AnswerTime);
        kill(Environment.ProcessId, SIGTERM);
    });

    private Task SuspendAsync(string action, string verb)
    {
        _log.Info($"PowerService: {action}");
        return RunAsync(action, "systemctl", verb);
    }

    private async Task<bool> IsLockedAsync(string action, string session) =>
        await RunAsync(action, "loginctl", "show-session", session, "-p", "LockedHint", "--value") == "yes";

    /// <summary>
    /// The app often runs outside any session, under the user's service manager, and one started over
    /// SSH has a session that is not the desktop. The system knows the user's desktop session.
    /// </summary>
    private async Task<string> FindDesktopSessionAsync(string action)
    {
        var ownId = _getEnvironmentVariable("XDG_SESSION_ID");
        var own = string.IsNullOrWhiteSpace(ownId) ? null : await ReadSessionAsync(action, ownId);
        if (own is { IsGraphical: true }) return own.Id;

        // Without a graphical session this can name a text one, such as one over SSH.
        var displayId = await RunAsync(action, "loginctl", "show-user", _user, "-p", "Display", "--value");
        var display = displayId.Length == 0 ? null : await ReadSessionAsync(action, displayId);
        if (display is { IsGraphical: true }) return display.Id;

        // A desktop started with startx keeps the type of its console login. A display with a host name
        // comes from X forwarding over SSH and says nothing about this device's screen.
        if (_getEnvironmentVariable("DISPLAY")?.StartsWith(':') == true)
        {
            if (own is { IsAtSeat: true }) return own.Id;
            if (display is { IsAtSeat: true }) return display.Id;
        }

        throw Failure(action, $"{_user} has no desktop session");
    }

    /// <param name="IsAtSeat">Whether it was started at the device's own screen, so never over SSH.</param>
    private sealed record Session(string Id, bool IsGraphical, bool IsAtSeat);

    /// <summary>Null unless it is a running session of this user.</summary>
    private async Task<Session?> ReadSessionAsync(string action, string id)
    {
        var result = await StartAsync(
            action, "loginctl", "show-session", id,
            "-p", "Name", "-p", "Type", "-p", "Class", "-p", "State", "-p", "Seat", "-p", "Remote");
        // The variable can name a session that is gone.
        if (result.ExitCode != 0) return null;

        var properties = new Dictionary<string, string>();
        foreach (var line in result.Output.Split('\n'))
        {
            if (line.Split('=', 2) is [var name, var value]) properties[name] = value.Trim();
        }

        var isUsable = properties.GetValueOrDefault("Name") == _user
            // Not the login screen; newer systems also have "user-early" and similar.
            && properties.GetValueOrDefault("Class", "").StartsWith("user", StringComparison.Ordinal)
            && properties.GetValueOrDefault("State") != "closing";
        return isUsable
            ? new Session(
                id,
                IsGraphical: properties.GetValueOrDefault("Type") is "x11" or "wayland",
                IsAtSeat: properties.GetValueOrDefault("Seat", "").Length > 0
                    && properties.GetValueOrDefault("Remote") == "no")
            : null;
    }

    /// <summary>For requests that end the session this app and its tools may run in.</summary>
    private async Task EndAsync(string action, string tool, params string[] arguments)
    {
        _log.Info($"PowerService: {action}");
        var result = await StartAsync(action, tool, arguments);
        // The accepted request can end the tool before the tool ends by itself.
        if (result.ExitCode != EndedBySigterm) ThrowIfRefused(action, tool, result);
    }

    private async Task<string> RunAsync(string action, string tool, params string[] arguments)
    {
        var result = await StartAsync(action, tool, arguments);
        ThrowIfRefused(action, tool, result);
        return result.Output.Trim();
    }

    private async Task<ToolResult> StartAsync(string action, string tool, params string[] arguments)
    {
        try
        {
            return await _run(tool, arguments);
        }
        catch (Exception ex)
        {
            throw Failure(action, $"{tool}: {ProcessService.Reason(ex)}", ex);
        }
    }

    private static void ThrowIfRefused(string action, string tool, ToolResult result)
    {
        if (result.ExitCode == 0) return;
        var lines = result.Error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        throw Failure(action, lines.Length > 0
            ? string.Join(" ", lines)
            : $"{tool} ended with exit code {result.ExitCode}");
    }

    private static InvalidOperationException Failure(string action, string reason, Exception? cause = null) =>
        new($"Could not {action}: {reason}", cause);

    /// <summary>
    /// No time limit: the tool also waits while the system asks for a password on the device's screen.
    /// </summary>
    private static async Task<ToolResult> RunToolAsync(string tool, string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(tool, arguments)
        {
            // Without a terminal the desktop asks for the password, not a terminal nobody may see.
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        }) ?? throw new InvalidOperationException("did not start");

        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new ToolResult(process.ExitCode, await output, await error);
    }

    [DllImport("libc")]
    private static extern int kill(int pid, int signal);
}
