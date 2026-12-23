using System;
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
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                if (await _probe()) return true;
                if (attempt == Attempts) break;
                await Task.Delay(_interval);
            }

            _log.Info("Tray: this desktop shows no tray icons");
        }
        catch (Exception ex)
        {
            _log.Warning($"Tray: could not look for a tray: {ex.GetType().Name}: {ex.Message}");
        }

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
