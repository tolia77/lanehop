using System;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Desktop.Services;
using Desktop.Services.Clipboard;
using Desktop.Services.Display;
using Desktop.Services.Interfaces;

namespace Desktop.Platform;

/// <summary>
/// Runtime platform detection and DI registration for platform-specific services.
/// </summary>
public static class PlatformServices
{
    /// <summary>Apart from <see cref="Register"/>: it decides whether the rest is created at all.</summary>
    public static ISingleInstance CreateSingleInstance(LogService log)
    {
        if (OperatingSystem.IsWindows()) return new Windows.WindowsSingleInstance(log);
        if (OperatingSystem.IsLinux())
        {
            return new Linux.LinuxSingleInstance(log, Linux.LinuxSingleInstance.DirectoryFor(
                Environment.GetEnvironmentVariable,
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
        }

        throw new PlatformNotSupportedException($"Platform not supported: {RuntimeInformation.OSDescription}");
    }

    public static void Register(IServiceCollection services)
    {
        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<ITokenStorageService, Windows.WindowsTokenStorageService>();
            services.AddSingleton<ISystemInfoService, Windows.WindowsSystemInfoService>();
            services.AddSingleton<IAutoStartService, Windows.WindowsAutoStartService>();
            services.AddSingleton<IPowerService>(sp =>
                new Windows.WindowsPowerService(sp.GetRequiredService<LogService>()));
            services.AddSingleton<ITrayAvailability, Windows.WindowsTrayAvailability>();

            // Phase 45: real WASAPI loopback capture. ServiceCollectionExtensions registers the
            // fake afterwards only when ENABLE_FAKE_AUDIO is set, which then overrides this (D-08).
            services.AddSingleton<IAudioCaptureService>(sp =>
                new Windows.WindowsAudioCaptureService(sp.GetRequiredService<LogService>()));
        }
        else if (OperatingSystem.IsLinux())
        {
            services.AddSingleton<ITokenStorageService, Linux.LinuxTokenStorageService>();
            services.AddSingleton<ISystemInfoService, Linux.LinuxSystemInfoService>();
            services.AddSingleton<IAutoStartService, Linux.LinuxAutoStartService>();
            services.AddSingleton<IPowerService>(sp =>
                new Linux.LinuxPowerService(sp.GetRequiredService<LogService>()));
            services.AddSingleton<ITrayAvailability>(sp =>
                new Linux.LinuxTrayAvailability(sp.GetRequiredService<LogService>()));

            // Phase 46: parec/pw-record subprocess capture of the default sink's monitor.
            // ServiceCollectionExtensions registers the fake afterwards only when ENABLE_FAKE_AUDIO
            // is set, which then overrides this (D-08).
            services.AddSingleton<IAudioCaptureService>(sp =>
                new Linux.LinuxAudioCaptureService(sp.GetRequiredService<LogService>()));
        }
        else
        {
            throw new PlatformNotSupportedException(
                $"Platform not supported: {RuntimeInformation.OSDescription}");
        }

        // Screen, keyboard and mouse are reachable only through the backend, so nothing can use
        // one of them without its status.
        services.AddSingleton<IDisplayBackend>(sp => DisplayBackendSelector.Select(
            DisplayBackendCatalog.ForCurrentSystem(), sp.GetRequiredService<LogService>()));

        services.AddSingleton<ISystemClipboard>(sp =>
            ClipboardCatalog.ForCurrentSystem(sp.GetRequiredService<LogService>()));
    }
}
