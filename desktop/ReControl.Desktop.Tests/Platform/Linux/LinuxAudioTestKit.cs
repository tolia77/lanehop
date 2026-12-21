using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using ReControl.Desktop.Platform.Linux;
using ReControl.Desktop.Platform.Linux.Audio;
using ReControl.Desktop.Services;
using ReControl.Desktop.Services.Audio;
using ReControl.Desktop.Tests.Platform.Linux.Audio;
using Xunit;

namespace ReControl.Desktop.Tests.Platform.Linux;

/// <summary>Shared wiring for the LinuxAudioCaptureService tests.</summary>
internal sealed class LinuxAudioTestKit : IDisposable
{
    public static readonly LinuxAudioTimings FastTimings = new(
        StartBudgetMs: 300, PactlInfoTimeoutMs: 150, DebounceMs: 20,
        RecoveryIntervalMs: 50, MinRestartSpacingMs: 0, WatchdogTickMs: 10,
        RecorderStallMs: 60_000); // scripted recorders go quiet; stall tests opt in

    public const string SinkA = "alsa_output.pci-0000_00_1f.3.analog-stereo";
    public const string SinkB = "bluez_output.AA_BB_CC_DD_EE_FF.1";

    public static string Info(string? sink = SinkA, string server = "pulseaudio") =>
        $"Server String: /run/user/1000/pulse/native\nServer Name: {server}\nDefault Sink: {sink ?? "@DEFAULT_SINK@"}\n";

    public FakeProcessLauncher Launcher { get; } = new();
    public ConcurrentQueue<AudioCaptureStatus> Events { get; } = new();
    public ConcurrentQueue<byte[]> Frames { get; } = new();
    public LinuxAudioCaptureService Service { get; }

    public LinuxAudioTestKit(LinuxCaptureBackend backend = LinuxCaptureBackend.PulseProtocol, LinuxAudioTimings? timings = null)
    {
        var executables = backend switch
        {
            LinuxCaptureBackend.PulseProtocol => new[] { "/usr/bin/parec", "/usr/bin/pactl" },
            LinuxCaptureBackend.PipeWireNative => new[] { "/usr/bin/pw-record" },
            _ => Array.Empty<string>(),
        };
        var set = new HashSet<string>(executables);
        Service = new LinuxAudioCaptureService(new LogService("error"), Launcher,
            new LinuxAudioToolLocator("/usr/bin", set.Contains), timings ?? FastTimings);
        Service.StatusChanged += s => Events.Enqueue(s);
        Service.OnAudioFrame += (buf, len) => Frames.Enqueue(buf.AsSpan(0, len).ToArray());
    }

    /// <summary>Default happy-path scripts: pactl info OK, parec streams with an initial chunk, subscribe idle.</summary>
    public LinuxAudioTestKit HappyPulse(string? sink = SinkA)
    {
        Launcher.Script("pactl info", new FakeScript.ExitWith(0, Info(sink)));
        Launcher.Script("parec", new FakeScript.Stream(new byte[64]));
        Launcher.Script("pactl subscribe", new FakeScript.Stream());
        return this;
    }

    public static void WaitUntil(Func<bool> condition, int timeoutMs = 2000, string? because = null)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) Assert.Fail($"Timed out waiting: {because ?? "condition"}");
            Thread.Sleep(5);
        }
    }

    public List<AudioCaptureStatus> EventList => Events.ToList();

    public void Dispose() => Service.Dispose();
}
