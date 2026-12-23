using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Services;
using Desktop.Services.Interfaces;

namespace Desktop.Platform.Linux;

/// <summary>
/// Looks for the StatusNotifierWatcher on the session bus, which Avalonia's tray icon needs. GNOME
/// has it only with an extension.
/// </summary>
internal sealed class LinuxTrayAvailability : ITrayAvailability
{
    // At login the tray may come up after this app.
    private const int Attempts = 11;
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    private readonly LogService _log;
    private readonly Func<Task<bool>> _probe;
    private readonly TimeSpan _interval;

    /// <remarks>The probe and interval are a test seam; production passes only the log.</remarks>
    public LinuxTrayAvailability(LogService log, Func<Task<bool>>? probe = null, TimeSpan? interval = null)
    {
        _log = log;
        _probe = probe ?? WatcherExistsAsync;
        _interval = interval ?? DefaultInterval;
    }

    public async Task<bool> WaitForTrayAsync()
    {
        Exception? failure = null;
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            if (attempt > 1) await Task.Delay(_interval);
            try
            {
                if (await _probe()) return true;
                failure = null;
            }
            catch (Win32Exception ex)
            {
                // The look-up tool cannot be started, which looking again would not change.
                failure = ex;
                break;
            }
            catch (Exception ex)
            {
                // For example a timeout on a session bus that is busy at login.
                failure = ex;
            }
        }

        if (failure is null)
            _log.Info("Tray: this desktop shows no tray icons");
        else
            _log.Warning($"Tray: could not look for a tray: {failure.GetType().Name}: {failure.Message}");

        return false;
    }

    private static async Task<bool> WatcherExistsAsync()
    {
        using var process = Process.Start(new ProcessStartInfo("busctl")
        {
            ArgumentList =
            {
                "--user", "call", "org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus",
                "NameHasOwner", "s", "org.kde.StatusNotifierWatcher",
            },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        }) ?? throw new InvalidOperationException("busctl did not start");

        using var timeout = new CancellationTokenSource(ProbeTimeout);
        try
        {
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode == 0
                ? output.Trim() == "b true"
                : throw new InvalidOperationException($"busctl exited with {process.ExitCode}");
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            throw;
        }
    }
}
