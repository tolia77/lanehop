using System;
using Microsoft.Extensions.Configuration;

namespace ReControl.Desktop.AppStart;

/// <summary>
/// Application configuration resolved once at startup and injected as a singleton.
/// Replaces the former .env / DotNetEnv setup: values come from appsettings.json
/// (production defaults, always shipped), appsettings.Development.json (copied to the
/// output directory on Debug builds only), and finally environment variables.
/// </summary>
public sealed class AppConfig
{
    /// <summary>Backend REST API base, e.g. https://example.com — required for the app to work.</summary>
    public string ApiBaseUrl { get; init; } = "";

    /// <summary>ActionCable endpoint, e.g. wss://example.com/cable.</summary>
    public string WsUrl { get; init; } = "";

    /// <summary>Web UI base for the "sign up" link; falls back to <see cref="ApiBaseUrl"/> when unset.</summary>
    public string? FrontendUrl { get; init; }

    /// <summary>Minimum recorded log level: debug | info | warn | error. Unset = debug.</summary>
    public string? LogLevel { get; init; }

    /// <summary>
    /// Development/diagnostic opt-in: registers <c>FakeAudioCaptureService</c> as the
    /// <c>IAudioCaptureService</c> implementation. D-08 hard rule: this must NEVER become
    /// an implicit default on a real machine — it exists purely so `audio.start` can be
    /// demonstrated/tested before Phase 45/46 ship real platform capture. Defaults to false;
    /// no shipped appsettings.json key ever sets it true.
    /// </summary>
    public bool EnableFakeAudio { get; init; }

    /// <summary>
    /// When <see cref="EnableFakeAudio"/> is true, selects the fake source's silence mode
    /// (all-zero PCM) instead of the default audible 440 Hz sine tone (D-06). Reachable by
    /// config/env without a rebuild. Defaults to false (tone).
    /// </summary>
    public bool FakeAudioSilent { get; init; }

    /// <summary>
    /// When <see cref="EnableFakeAudio"/> is true, makes the fake source simulate a machine with
    /// no audio device: <c>Start()</c> reports <c>Unavailable(NoDevice)</c> and emits nothing.
    /// For exercising the "audio unavailable" path off-Windows (Phase 45). Defaults to false.
    /// </summary>
    public bool FakeAudioUnavailable { get; init; }

    /// <summary>
    /// Builds configuration from the application base directory (not the CWD, which
    /// differs when the app is launched from a shortcut or an installed location).
    /// Both JSON files are optional so an environment-variable-only launch — e.g.
    /// run_guest.sh pointing a published build at another host — still works.
    /// </summary>
    public static AppConfig Load()
    {
        var config = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile("appsettings.Development.json", optional: true)
            .AddEnvironmentVariables()
            .Build();

        bool.TryParse(Resolve(config, "ENABLE_FAKE_AUDIO", "ReControl:EnableFakeAudio"), out var enableFakeAudio);
        bool.TryParse(Resolve(config, "FAKE_AUDIO_SILENT", "ReControl:FakeAudioSilent"), out var fakeAudioSilent);
        bool.TryParse(Resolve(config, "FAKE_AUDIO_UNAVAILABLE", "ReControl:FakeAudioUnavailable"), out var fakeAudioUnavailable);

        return new AppConfig
        {
            ApiBaseUrl = Resolve(config, "API_BASE_URL", "ReControl:ApiBaseUrl") ?? "",
            WsUrl = Resolve(config, "WS_URL", "ReControl:WsUrl") ?? "",
            FrontendUrl = Resolve(config, "FRONTEND_URL", "ReControl:FrontendUrl"),
            LogLevel = Resolve(config, "LOG_LEVEL", "ReControl:LogLevel"),
            EnableFakeAudio = enableFakeAudio,
            FakeAudioSilent = fakeAudioSilent,
            FakeAudioUnavailable = fakeAudioUnavailable,
        };
    }

    /// <summary>
    /// Environment variables keep the flat legacy names (API_BASE_URL, WS_URL, ...) and win
    /// over both JSON files — checked first rather than relying on provider order, because
    /// the JSON keys are nested under "ReControl" and would not otherwise be overridden.
    /// </summary>
    private static string? Resolve(IConfiguration config, string envKey, string jsonKey)
    {
        var value = config[envKey];
        if (string.IsNullOrWhiteSpace(value))
            value = config[jsonKey];
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}
