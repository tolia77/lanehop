using System;
using System.Collections.Generic;

namespace ReControl.Desktop.Platform.Linux.Audio;

/// <summary>
/// argv for the Linux audio tools, exactly as in contracts/linux-capture.md (flags verified
/// against pulseaudio-utils 16.1 and pipewire 0.3.65, T070). Pure.
/// </summary>
internal static class LinuxCaptureCommand
{
    /// <summary>Added to every child's environment: <c>pactl</c> labels are localized otherwise.</summary>
    public static IReadOnlyDictionary<string, string> Env { get; } = new Dictionary<string, string> { ["LC_ALL"] = "C" };

    public static (string File, string[] Args) PactlInfo(LinuxAudioTools tools) => (RequirePactl(tools), new[] { "info" });

    public static (string File, string[] Args) PactlSubscribe(LinuxAudioTools tools) => (RequirePactl(tools), new[] { "subscribe" });

    /// <summary>
    /// The recorder writing raw s16le 48 kHz mono to stdout. The monitor of the default sink is
    /// resolved by the server (<c>@DEFAULT_MONITOR@</c> / <c>stream.capture.sink</c>), never by name.
    /// </summary>
    public static (string File, string[] Args) Recorder(LinuxAudioTools tools) => tools.Backend switch
    {
        LinuxCaptureBackend.PulseProtocol => (tools.Parec!, new[]
        {
            "--device=@DEFAULT_MONITOR@", "--format=s16le", "--rate=48000", "--channels=1",
            "--latency-msec=20", "--raw", "--client-name=ReControl", "--stream-name=ReControl audio capture",
        }),
        LinuxCaptureBackend.PipeWireNative => (tools.PwRecord!, new[]
        {
            "-P", "stream.capture.sink=true", "--format=s16", "--rate=48000", "--channels=1",
            "--latency=20ms", "-",
        }),
        _ => throw new InvalidOperationException("No Linux audio capture backend available"),
    };

    private static string RequirePactl(LinuxAudioTools tools) =>
        tools.Backend == LinuxCaptureBackend.PulseProtocol && tools.Pactl != null
            ? tools.Pactl
            : throw new InvalidOperationException("pactl is only used with the PulseAudio-protocol backend");
}
