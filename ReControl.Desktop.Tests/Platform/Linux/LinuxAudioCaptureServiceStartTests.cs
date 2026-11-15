using System;
using System.Diagnostics;
using System.Threading;
using ReControl.Desktop.Platform.Linux.Audio;
using ReControl.Desktop.Services.Audio;
using ReControl.Desktop.Tests.Platform.Linux.Audio;
using Xunit;
using static ReControl.Desktop.Tests.Platform.Linux.LinuxAudioTestKit;

namespace ReControl.Desktop.Tests.Platform.Linux;

public class LinuxAudioCaptureServiceStartTests
{
    [Fact]
    public void NoToolsIsNotSupported()
    {
        using var kit = new LinuxAudioTestKit(LinuxCaptureBackend.None);
        kit.Service.Start();

        Assert.Equal(AudioCaptureStatus.Unavailable(AudioUnavailableReason.NotSupported), kit.Service.Status);
        Assert.Empty(kit.Launcher.Starts);
        Assert.Equal(new[] { AudioCaptureStatus.Unavailable(AudioUnavailableReason.NotSupported) }, kit.EventList);
    }

    [Fact]
    public void ServerRefusedIsAudioServiceUnavailable()
    {
        using var kit = new LinuxAudioTestKit();
        kit.Launcher.Script("pactl info", new FakeScript.ExitWith(1, "", "Connection failure: Connection refused"));
        kit.Service.Start();

        Assert.Equal(AudioCaptureStatus.Unavailable(AudioUnavailableReason.AudioServiceUnavailable), kit.Service.Status);
        Assert.Equal(0, kit.Launcher.Count("parec"));
    }

    [Fact]
    public void HungPactlIsKilledAndReported()
    {
        using var kit = new LinuxAudioTestKit();
        kit.Launcher.Script("pactl info", new FakeScript.Hang());
        var sw = Stopwatch.StartNew();
        kit.Service.Start();

        Assert.True(sw.ElapsedMilliseconds < FastTimings.PactlInfoTimeoutMs + 250, $"took {sw.ElapsedMilliseconds} ms");
        Assert.Equal(AudioCaptureStatus.Unavailable(AudioUnavailableReason.AudioServiceUnavailable), kit.Service.Status);
        Assert.True(kit.Launcher.Last("pactl info")!.KillCount > 0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void NoDefaultSinkIsNoDevice(string? sink)
    {
        using var kit = new LinuxAudioTestKit();
        kit.Launcher.Script("pactl info", new FakeScript.ExitWith(0, Info(sink)));
        kit.Service.Start();

        Assert.Equal(AudioCaptureStatus.Unavailable(AudioUnavailableReason.NoDevice), kit.Service.Status);
        Assert.Equal(0, kit.Launcher.Count("parec"));
    }

    [Fact]
    public void HappyPathCapturesWithContractArgvAndCLocale()
    {
        using var kit = new LinuxAudioTestKit().HappyPulse();
        kit.Service.Start();

        Assert.Equal(AudioCaptureStatus.Capturing, kit.Service.Status);
        Assert.Equal(new[] { AudioCaptureStatus.Capturing }, kit.EventList);

        var parec = Assert.Single(kit.Launcher.Starts, s => s.Key == "parec");
        var expected = LinuxCaptureCommand.Recorder(new LinuxAudioTools(LinuxCaptureBackend.PulseProtocol, "/usr/bin/parec", "/usr/bin/pactl", null));
        Assert.Equal(expected.File, parec.File);
        Assert.Equal(expected.Args, parec.Args);
        Assert.All(kit.Launcher.Starts, s => Assert.Equal("C", s.Env["LC_ALL"]));
        Assert.Equal(1, kit.Launcher.Count("pactl subscribe"));
    }

    [Fact]
    public void RecorderExitingWithNoSuchEntityIsNoDevice()
    {
        using var kit = new LinuxAudioTestKit();
        kit.Launcher.Script("pactl info", new FakeScript.ExitWith(0, Info()));
        kit.Launcher.Script("parec", new FakeScript.ExitWith(1, "", "Stream error: No such entity"));
        kit.Service.Start();

        Assert.Equal(AudioCaptureStatus.Unavailable(AudioUnavailableReason.NoDevice), kit.Service.Status);
        Assert.Equal(0, kit.Launcher.Count("pactl subscribe"));
    }

    [Fact]
    public void SilentButAliveRecorderIsCapturingAtDeadline()
    {
        using var kit = new LinuxAudioTestKit();
        kit.Launcher.Script("pactl info", new FakeScript.ExitWith(0, Info()));
        kit.Launcher.Script("parec", new FakeScript.Stream());
        kit.Launcher.Script("pactl subscribe", new FakeScript.Stream());
        var sw = Stopwatch.StartNew();
        kit.Service.Start();

        Assert.Equal(AudioCaptureStatus.Capturing, kit.Service.Status);
        Assert.True(sw.ElapsedMilliseconds < FastTimings.StartBudgetMs, $"took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void PipeWireBackendNeverCallsPactl()
    {
        using var kit = new LinuxAudioTestKit(LinuxCaptureBackend.PipeWireNative);
        kit.Launcher.Script("pw-record", new FakeScript.Stream(new byte[64]));
        kit.Service.Start();

        Assert.Equal(AudioCaptureStatus.Capturing, kit.Service.Status);
        Assert.Equal(0, kit.Launcher.Count("pactl info"));
        Assert.Equal(0, kit.Launcher.Count("pactl subscribe"));
        Assert.Contains("stream.capture.sink=true", Assert.Single(kit.Launcher.Starts).Args);
    }

    [Fact]
    public void StartIsIdempotent()
    {
        using var kit = new LinuxAudioTestKit().HappyPulse();
        kit.Service.Start();
        kit.Service.Start();

        Assert.Equal(1, kit.Launcher.Count("parec"));
        Assert.Single(kit.EventList);
    }

    [Fact]
    public void LauncherFailureNeverThrows()
    {
        using var kit = new LinuxAudioTestKit();
        kit.Launcher.Script("pactl info", new FakeScript.Throw(new InvalidOperationException("boom")));
        kit.Service.Start();

        Assert.Equal(AudioCaptureStatus.Unavailable(AudioUnavailableReason.Error), kit.Service.Status);
    }

    [Fact]
    public void MissingToolAtSpawnIsNotSupported()
    {
        using var kit = new LinuxAudioTestKit();
        kit.Launcher.Script("pactl info", new FakeScript.ExitWith(0, Info()));
        kit.Launcher.Script("parec", new FakeScript.Throw(new ToolNotFoundException("/usr/bin/parec")));
        kit.Service.Start();

        Assert.Equal(AudioCaptureStatus.Unavailable(AudioUnavailableReason.NotSupported), kit.Service.Status);
    }

    [Fact]
    public void FailedFirstStartDoesNotRetryOnItsOwn()
    {
        using var kit = new LinuxAudioTestKit();
        kit.Launcher.Script("pactl info", new FakeScript.ExitWith(1, "", "Connection refused"));
        kit.Service.Start();
        Thread.Sleep(FastTimings.RecoveryIntervalMs * 3);

        Assert.Equal(1, kit.Launcher.Count("pactl info"));
        Assert.Single(kit.EventList);
    }
}
