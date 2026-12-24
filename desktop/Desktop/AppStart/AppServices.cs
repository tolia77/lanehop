using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Desktop.Host;
using Desktop.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Desktop.AppStart;

/// <summary>What every start needs before the host can run, with or without a window.</summary>
internal static class AppServices
{
    public static IServiceProvider Build(HostMode mode)
    {
        // appsettings.json (+ Development overrides on Debug builds, + environment
        // variables) resolved once and handed to the container as a singleton.
        var services = ServiceCollectionExtensions.BuildApplicationServices(AppConfig.Load(), mode);

        // Initialize FFmpeg for video encoding (uses system FFmpeg libraries)
        SIPSorceryMedia.FFmpeg.FFmpegInit.Initialise(
            SIPSorceryMedia.FFmpeg.FfmpegLogLevelEnum.AV_LOG_WARNING,
            FindFFmpegLibPath());

        var log = services.GetRequiredService<LogService>();
        log.Info($"Starting up in {mode} mode");

        // Global safety net for unobserved Task exceptions — log and suppress
        // to prevent finalizer-thread crashes (.NET 6+ unobserved tasks throw by default).
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            log.Error($"Unobserved task exception: {e.Exception.Message}");
            e.SetObserved();
        };

        return services;
    }

    private static string? FindFFmpegLibPath()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var local = Path.Combine(AppContext.BaseDirectory, "ffmpeg");
            if (Directory.Exists(local) &&
                Directory.GetFiles(local, "avcodec-62.dll").Length > 0)
                return local;
            return null;
        }

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return null;

        // App-relative check first: an installed app bundles ffmpeg/ in its install dir
        var appLocal = Path.Combine(AppContext.BaseDirectory, "ffmpeg");
        if (Directory.Exists(appLocal) &&
            Directory.GetFiles(appLocal, "libavcodec.so.62*").Length > 0)
            return appLocal;

        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x86_64-linux-gnu",
            Architecture.Arm64 => "aarch64-linux-gnu",
            _ => null
        };

        string[] searchPaths = arch != null
            ? [$"/usr/lib/{arch}", "/usr/lib64", "/usr/lib"]
            : ["/usr/lib64", "/usr/lib"];

        foreach (var path in searchPaths)
        {
            if (Directory.Exists(path) &&
                Directory.GetFiles(path, "libavcodec.so.62*").Length > 0)
                return path;
        }

        return null;
    }
}
