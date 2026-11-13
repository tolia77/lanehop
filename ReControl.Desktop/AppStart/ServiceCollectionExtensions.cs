using System;
using Microsoft.Extensions.DependencyInjection;
using Avalonia.Threading;
using ReControl.Desktop.Commands;
using ReControl.Desktop.Models;
using ReControl.Desktop.Platform;
using ReControl.Desktop.Services;
using ReControl.Desktop.Services.Clipboard;
using ReControl.Desktop.Services.Files;
using ReControl.Desktop.Services.Interfaces;
using ReControl.Desktop.ViewModels;
using ReControl.Desktop.WebSocket;

namespace ReControl.Desktop.AppStart;

public static class ServiceCollectionExtensions
{
    public static IServiceProvider BuildApplicationServices(AppConfig config, Action onAuthFailure)
    {
        var services = new ServiceCollection();

        // Register shared services
        services.AddSingleton(config);
        services.AddSingleton<LogService>(_ => new LogService(config.LogLevel));
        services.AddSingleton<AllowlistService>();

        // Clipboard sync singletons. The IClipboardWatcher and ClipboardSyncService are
        // process-wide. The watcher's Start() is called ONLY by MainWindow.OnOpened; calling
        // BuildApplicationServices outside of fresh-process boot (e.g. a test harness or a
        // logout/login flow that re-resolves DI) would produce a watcher whose Start() is
        // never invoked, silently disabling clipboard sync.
        services.AddSingleton<ClipboardLoopGate>(_ => new ClipboardLoopGate(new SystemClock()));
        services.AddSingleton<ClipboardSettingsStore>(_ => new ClipboardSettingsStore(ClipboardSettingsPaths.DefaultJsonPath()));
        services.AddSingleton<ClipboardSettingsWatcher>(sp =>
        {
            var store = sp.GetRequiredService<ClipboardSettingsStore>();
            // Do NOT capture sync.OnSettingsChanged as a method-group on a specific
            // instance; re-resolve through the provider at callback time so the watcher
            // can pick up a replacement ClipboardSyncService if DI is ever rebuilt.
            return new ClipboardSettingsWatcher(
                store.JsonPath,
                () => sp.GetRequiredService<ClipboardSyncService>().OnSettingsChanged());
        });
        services.AddSingleton<IClipboardWatcher>(sp => ClipboardWatcherFactory.Create(sp.GetRequiredService<LogService>()));
        services.AddSingleton<ClipboardSyncService>();

        // Register platform-specific services
        PlatformServices.Register(services);

        // D-08 hard rule: the fake audio source is a development/diagnostic opt-in ONLY,
        // gated behind an explicit config/env flag. It must never become an implicit
        // default on a real machine. Registered here (after PlatformServices.Register,
        // not inside it) so that PlatformServices stays the home of real per-platform
        // implementations (Phases 45/46 add WindowsAudioCaptureService /
        // LinuxAudioCaptureService there); running after it also means an explicit flag
        // can override a real implementation if a developer deliberately asks for the
        // fake. With the flag absent, no IAudioCaptureService is registered at all --
        // resolving it from the container returns null and SetAudioEnabled(true)
        // logs the honest "no audio capture implementation registered" state, which is
        // exactly what Phase 45's ACAP-05 "audio unavailable" reporting builds on.
        if (config.EnableFakeAudio)
        {
            services.AddSingleton<IAudioCaptureService>(sp =>
            {
                var log = sp.GetRequiredService<LogService>();
                log.Info($"AppStart: FAKE audio capture source is ACTIVE (silent={config.FakeAudioSilent}, unavailable={config.FakeAudioUnavailable}) -- development/diagnostic opt-in only, never a real-machine default (D-08)");
                return new FakeAudioCaptureService(silent: config.FakeAudioSilent, unavailable: config.FakeAudioUnavailable);
            });
        }

        // Register API client
        AuthService? authService = null;
        services.AddSingleton<ApiClient>(sp =>
        {
            var baseUrl = string.IsNullOrWhiteSpace(config.ApiBaseUrl)
                ? throw new InvalidOperationException(
                    "ApiBaseUrl is not configured. Set ReControl:ApiBaseUrl in appsettings.json or the API_BASE_URL environment variable.")
                : config.ApiBaseUrl;
            var log = sp.GetRequiredService<LogService>();
            
            // ReSharper disable AccessToModifiedClosure
            return new ApiClient(
                baseUrl,
                log,
                getAccessToken: () => authService?.GetAccessToken(),
                refreshTokens: () => authService?.RefreshTokensAsync() ?? System.Threading.Tasks.Task.FromResult(false));
            // ReSharper restore AccessToModifiedClosure
        });

        // Register AuthService
        services.AddSingleton<AuthService>(sp =>
        {
            var apiClient = sp.GetRequiredService<ApiClient>();
            var tokenStorage = sp.GetRequiredService<ITokenStorageService>();
            var log = sp.GetRequiredService<LogService>();
            var systemInfo = sp.GetRequiredService<ISystemInfoService>();
            
            var svc = new AuthService(apiClient, tokenStorage, log, systemInfo);
            authService = svc;
            return svc;
        });

        // Register WebSocketClient
        services.AddSingleton<WebSocketClient>(sp =>
        {
            var log = sp.GetRequiredService<LogService>();
            var auth = sp.GetRequiredService<AuthService>();
            return new WebSocketClient(
                log,
                config.WsUrl,
                getAccessToken: () => System.Threading.Tasks.Task.FromResult(auth.GetAccessToken()),
                refreshTokens: () => auth.RefreshTokensAsync(),
                onAuthFailure: onAuthFailure);
        });

        // Register CommandJsonParser
        services.AddSingleton<CommandJsonParser>();

        // Register TerminalService
        services.AddSingleton<ITerminalService>(sp =>
        {
            var log = sp.GetRequiredService<LogService>();
            return new TerminalService(log);
        });

        // Register ProcessService
        services.AddSingleton<ProcessService>();

        // Register InputStateTracker
        services.AddSingleton<InputStateTracker>();

        // Register TurnCredentialsService
        services.AddSingleton<TurnCredentialsService>(sp =>
        {
            var apiClient = sp.GetRequiredService<ApiClient>();
            var log = sp.GetRequiredService<LogService>();
            return new TurnCredentialsService(apiClient, log);
        });

        // Register CommandDispatcher
        services.AddSingleton<CommandDispatcher>(sp =>
        {
            var jsonParser = sp.GetRequiredService<CommandJsonParser>();
            var log = sp.GetRequiredService<LogService>();
            var ws = sp.GetRequiredService<WebSocketClient>();
            var terminal = sp.GetRequiredService<ITerminalService>();
            var processService = sp.GetRequiredService<ProcessService>();
            var power = sp.GetRequiredService<IPowerService>();
            var keyboard = sp.GetRequiredService<IKeyboardService>();
            var mouse = sp.GetRequiredService<IMouseService>();
            var inputTracker = sp.GetRequiredService<InputStateTracker>();
            var screenCapture = sp.GetService<IScreenCaptureService>();
            var allowlist = sp.GetRequiredService<AllowlistService>();
            var clipboardSync = sp.GetRequiredService<ClipboardSyncService>();
            var turnCreds = sp.GetRequiredService<TurnCredentialsService>();
            var audioCapture = sp.GetService<IAudioCaptureService>();

            return new CommandDispatcher(jsonParser, log, msg => ws.SendAsync(msg), terminal, processService, power, keyboard, mouse, inputTracker, allowlist, screenCapture, clipboardSync, turnCreds.FetchAsync, audioCapture);
        });

        // Register ViewModels
        services.AddTransient<LoginViewModel>();
        services.AddTransient<DashboardViewModel>();
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<LogsViewModel>();
        services.AddTransient<MainViewModel>();

        var serviceProvider = services.BuildServiceProvider();

        // Eagerly resolve AuthService so the closure reference is set
        _ = serviceProvider.GetRequiredService<AuthService>();

        // Eagerly resolve so the singleton is constructed and the watcher subscription is wired.
        // Watcher.Start() is called from MainWindow.OnOpened (UI-thread context required for Win32 HWND_MESSAGE).
        _ = serviceProvider.GetRequiredService<ClipboardSyncService>();
        _ = serviceProvider.GetRequiredService<ClipboardSettingsWatcher>();

        return serviceProvider;
    }
}
