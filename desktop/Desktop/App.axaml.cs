using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;
using Desktop.AppStart;
using Desktop.Commands;
using Desktop.Services;
using Desktop.Services.Interfaces;

namespace Desktop;

public partial class App : Application
{
    public static IServiceProvider Services { get; private set; } = null!;
    /// <summary>Tells this copy when another launch asks for its window. Null in the XAML previewer.</summary>
    public ISingleInstance? SingleInstance { get; init; }

    private AppWindowManager? _windowManager;
    private int _audioShutdownDone;

    // Upper bound for audio teardown at quit, so a hung native call cannot block exit.
    private const int AudioShutdownBudgetMs = 2000;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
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

    public override void OnFrameworkInitializationCompleted()
    {
        // appsettings.json (+ Development overrides on Debug builds, + environment
        // variables) resolved once and handed to the container as a singleton.
        var config = AppConfig.Load();

        // Build DI container via bootstrapper
        Services = ServiceCollectionExtensions.BuildApplicationServices(
            config,
            onAuthFailure: () =>
            {
                var log = Services.GetRequiredService<LogService>();
                log.Warning("WebSocket auth failure: transitioning to login");
                Avalonia.Threading.Dispatcher.UIThread.Post(() => _windowManager?.HandleLogout());
            });

        // Initialize FFmpeg for video encoding (uses system FFmpeg libraries)
        SIPSorceryMedia.FFmpeg.FFmpegInit.Initialise(
            SIPSorceryMedia.FFmpeg.FfmpegLogLevelEnum.AV_LOG_WARNING,
            FindFFmpegLibPath());

        // Log startup
        var logService = Services.GetRequiredService<LogService>();
        logService.Info("Starting up");

        // Global safety net for unobserved Task exceptions — log and suppress
        // to prevent finalizer-thread crashes (.NET 6+ unobserved tasks throw by default).
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            logService.Error($"Unobserved task exception: {e.Exception.Message}");
            e.SetObserved();
        };

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Nothing else disposes the service graph at quit: without this, a Linux audio
            // recorder child (parec / pw-record / pactl subscribe) outlives the app (R48-07).
            // ShutdownRequested covers OS/session-initiated shutdown; Exit covers the tray Quit
            // path (desktop.Shutdown()).
            desktop.ShutdownRequested += (_, _) => ShutdownAudio();
            desktop.Exit += (_, _) => ShutdownAudio();
            _windowManager = new AppWindowManager(this, Services, desktop);
            
            var startMinimized = desktop.Args?.Contains("--minimized") ?? false;
            _windowManager.Start(startMinimized);
            SingleInstance?.OnActivationRequested(_windowManager.BringToFront);
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Stops audio capture before the process exits: disposes the command dispatcher (which
    /// disposes WebRtcService and its audio controller), then the capture singleton. Each step
    /// is guarded and the whole sequence is capped at <see cref="AudioShutdownBudgetMs"/>.
    /// Runs once.
    /// </summary>
    private void ShutdownAudio()
    {
        if (Interlocked.Exchange(ref _audioShutdownDone, 1) == 1) return;
        var log = Services.GetService<LogService>();
        var teardown = Task.Run(() =>
        {
            try { Services.GetService<CommandDispatcher>()?.Dispose(); }
            catch (Exception ex) { log?.Error("App: command dispatcher dispose at shutdown failed", ex); }
            try { Services.GetService<IAudioCaptureService>()?.Dispose(); }
            catch (Exception ex) { log?.Error("App: audio capture dispose at shutdown failed", ex); }
        });
        if (!teardown.Wait(AudioShutdownBudgetMs))
        {
            log?.Warning($"App: audio shutdown exceeded {AudioShutdownBudgetMs} ms, exiting anyway");
        }
    }
}
