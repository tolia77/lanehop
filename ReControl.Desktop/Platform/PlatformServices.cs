using System;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using ReControl.Desktop.Services;
using ReControl.Desktop.Services.Interfaces;

namespace ReControl.Desktop.Platform;

/// <summary>
/// Runtime platform detection and DI registration for platform-specific services.
/// </summary>
public static class PlatformServices
{
    public static void Register(IServiceCollection services)
    {
        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<ITokenStorageService, Windows.WindowsTokenStorageService>();
            services.AddSingleton<ISystemInfoService, Windows.WindowsSystemInfoService>();
            services.AddSingleton<IAutoStartService, Windows.WindowsAutoStartService>();
            services.AddSingleton<IPowerService, Windows.WindowsPowerService>();

            services.AddSingleton<IKeyboardService, Windows.WindowsKeyboardService>();
            services.AddSingleton<IMouseService, Windows.WindowsMouseService>();
            // Prefer DXGI Desktop Duplication (much faster than GDI on real hardware);
            // fall back to GDI BitBlt if duplication is unavailable (common on VM /
            // headless display adapters).
            services.AddSingleton<IScreenCaptureService>(sp =>
            {
                var log = sp.GetRequiredService<LogService>();
                try
                {
                    return new Windows.DxgiScreenCaptureService(log);
                }
                catch (Exception ex)
                {
                    log.Info($"DxgiScreenCapture unavailable ({ex.Message}); falling back to GDI capture");
                    return new Windows.WindowsScreenCaptureService(log);
                }
            });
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
            services.AddSingleton<IPowerService, Linux.LinuxPowerService>();

            services.AddSingleton<IKeyboardService, Linux.LinuxKeyboardService>();
            services.AddSingleton<IMouseService, Linux.LinuxMouseService>();
            services.AddSingleton<IScreenCaptureService, Linux.X11ScreenCaptureService>();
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
    }
}
