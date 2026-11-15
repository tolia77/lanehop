using System;
using ReControl.Desktop.Platform.Linux.Audio;
using Xunit;

namespace ReControl.Desktop.Tests.Platform.Linux.Audio;

public class LinuxCaptureCommandTests
{
    private static readonly LinuxAudioTools Pulse = new(LinuxCaptureBackend.PulseProtocol, "/usr/bin/parec", "/usr/bin/pactl", null);
    private static readonly LinuxAudioTools PipeWire = new(LinuxCaptureBackend.PipeWireNative, null, null, "/usr/bin/pw-record");

    [Fact]
    public void PactlInfoAndSubscribe()
    {
        var info = LinuxCaptureCommand.PactlInfo(Pulse);
        Assert.Equal("/usr/bin/pactl", info.File);
        Assert.Equal(new[] { "info" }, info.Args);
        var subscribe = LinuxCaptureCommand.PactlSubscribe(Pulse);
        Assert.Equal("/usr/bin/pactl", subscribe.File);
        Assert.Equal(new[] { "subscribe" }, subscribe.Args);
    }

    [Fact]
    public void ParecRecorderUsesServerResolvedMonitor()
    {
        var (file, args) = LinuxCaptureCommand.Recorder(Pulse);
        Assert.Equal("/usr/bin/parec", file);
        Assert.Equal(new[]
        {
            "--device=@DEFAULT_MONITOR@", "--format=s16le", "--rate=48000", "--channels=1",
            "--latency-msec=20", "--raw", "--client-name=ReControl", "--stream-name=ReControl audio capture",
        }, args);
    }

    [Fact]
    public void PwRecordRecorderCapturesDefaultSink()
    {
        var (file, args) = LinuxCaptureCommand.Recorder(PipeWire);
        Assert.Equal("/usr/bin/pw-record", file);
        Assert.Equal(new[]
        {
            "-P", "stream.capture.sink=true", "--format=s16", "--rate=48000", "--channels=1",
            "--latency=20ms", "-",
        }, args);
    }

    [Fact]
    public void NeverBuildsAMonitorName()
    {
        foreach (var tools in new[] { Pulse, PipeWire })
            Assert.DoesNotContain(LinuxCaptureCommand.Recorder(tools).Args, a => a.Contains(".monitor", StringComparison.Ordinal));
    }

    [Fact]
    public void NoBackendThrows()
    {
        var none = new LinuxAudioTools(LinuxCaptureBackend.None, null, null, null);
        Assert.Throws<InvalidOperationException>(() => LinuxCaptureCommand.Recorder(none));
        Assert.Throws<InvalidOperationException>(() => LinuxCaptureCommand.PactlInfo(PipeWire));
    }

    [Fact]
    public void EnvironmentForcesCLocale()
    {
        Assert.Equal("C", LinuxCaptureCommand.Env["LC_ALL"]);
        Assert.Single(LinuxCaptureCommand.Env);
    }
}
