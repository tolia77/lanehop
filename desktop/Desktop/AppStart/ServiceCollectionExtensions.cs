using System;
using Microsoft.Extensions.DependencyInjection;
using Desktop.Commands;
using Desktop.Host;
using Desktop.Models;
using Desktop.Platform;
using Desktop.Services;
using Desktop.Services.Clipboard;
using Desktop.Services.Display;
using Desktop.Services.Files;
using Desktop.Services.Interfaces;
using Desktop.ViewModels;
using Desktop.WebSocket;

namespace Desktop.AppStart;

public static class ServiceCollectionExtensions
{
    public static IServiceProvider BuildApplicationServices(AppConfig config, HostMode mode) =>
        BuildApplicationServices(config, mode, PlatformServices.Register);

    /// <summary>Test seam: runs on a system without platform services of its own.</summary>
    internal static ServiceProvider BuildApplicationServices(
        AppConfig config, HostMode mode, Action<IServiceCollection> registerPlatform)
    {
        var services = new ServiceCollection();

        // Register shared services
        services.AddSingleton(config);
        services.AddSingleton<LogService>(_ => new LogService(config.LogLevel));
        services.AddSingleton<AllowlistService>();

        // Clipboard sync singletons, process-wide. PlatformServices registers the ISystemClipboard;
        // DeviceHost.Start starts it.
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
        services.AddSingleton<ClipboardSyncService>();

        // Register platform-specific services
        registerPlatform(services);

        // Replaces the real clipboard, which is then never created, so nothing can read it.
        if (!mode.AllowsClipboard)
            services.AddSingleton<ISystemClipboard>(_ => new UnavailableClipboard(UnavailableReason.LoginScreen));

        // D-08 hard rule: the fake audio source is a development/diagnostic opt-in ONLY,
        // gated behind an explicit config/env flag. It must never become an implicit
        // default on a real machine. Registered here (after PlatformServices.Register,
        // not inside it) so that PlatformServices stays the home of real per-platform
        // implementations (WindowsAudioCaptureService since Phase 45, LinuxAudioCaptureService
        // since Phase 46); running after it means an explicit flag overrides a real
        // implementation if a developer deliberately asks for the fake. Both platforms now
        // register a real service, which reports "unavailable / <reason>" itself when the
        // machine cannot capture (no device, no audio server, no tools).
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
                    "ApiBaseUrl is not configured. Set App:ApiBaseUrl in appsettings.json or the API_BASE_URL environment variable.")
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
                refreshTokens: () => auth.RefreshTokensAsync());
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
            var display = sp.GetRequiredService<IDisplayBackend>();
            var inputTracker = sp.GetRequiredService<InputStateTracker>();
            var allowlist = sp.GetRequiredService<AllowlistService>();
            var clipboardSync = sp.GetRequiredService<ClipboardSyncService>();
            var turnCreds = sp.GetRequiredService<TurnCredentialsService>();
            var audioCapture = sp.GetService<IAudioCaptureService>();

            return new CommandDispatcher(jsonParser, log, msg => ws.SendAsync(msg), terminal, processService, power, display.Keyboard, display.Mouse, inputTracker, allowlist, display, display.Screen, clipboardSync, turnCreds.FetchAsync, audioCapture, mode: mode);
        });

        // Owns the connection and everything behind it; windows only show its state
        services.AddSingleton<DeviceHost>();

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
        _ = serviceProvider.GetRequiredService<ClipboardSyncService>();
        _ = serviceProvider.GetRequiredService<ClipboardSettingsWatcher>();

        return serviceProvider;
    }
}
