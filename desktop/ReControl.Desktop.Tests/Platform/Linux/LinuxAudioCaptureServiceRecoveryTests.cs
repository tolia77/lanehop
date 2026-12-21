using System.Linq;
using System.Threading;
using ReControl.Desktop.Platform.Linux.Audio;
using ReControl.Desktop.Services.Audio;
using ReControl.Desktop.Tests.Platform.Linux.Audio;
using Xunit;
using static ReControl.Desktop.Tests.Platform.Linux.LinuxAudioTestKit;

namespace ReControl.Desktop.Tests.Platform.Linux;

public class LinuxAudioCaptureServiceRecoveryTests
{
    private static readonly AudioCaptureStatus Capturing = AudioCaptureStatus.Capturing;

    [Fact]
    public void DefaultSinkChangeRestartsOnlyTheRecorder()
    {
        using var kit = new LinuxAudioTestKit();
        kit.Launcher.Script("pactl info", new FakeScript.ExitWith(0, Info(SinkA)), new FakeScript.ExitWith(0, Info(SinkB)));
        kit.Launcher.Script("parec", new FakeScript.Stream(new byte[64]));
        kit.Launcher.Script("pactl subscribe", new FakeScript.Stream());
        kit.Service.Start();
        var first = kit.Launcher.Last("parec")!;

        kit.Launcher.Last("pactl subscribe")!.WriteLine("Event 'change' on server #4294967295");

        WaitUntil(() => kit.Launcher.Count("parec") == 2, because: "recorder restart on new sink");
        Assert.True(first.KillCount > 0);
        Assert.Equal(1, kit.Launcher.Count("pactl subscribe"));
        Assert.Equal(Capturing, kit.Service.Status);
        Assert.Equal(new[] { Capturing }, kit.EventList);
    }

    [Fact]
    public void UnchangedSinkDoesNotRestart()
    {
        using var kit = new LinuxAudioTestKit().HappyPulse();
        kit.Service.Start();

        kit.Launcher.Last("pactl subscribe")!.WriteLine("Event 'remove' on sink #57");

        WaitUntil(() => kit.Launcher.Count("pactl info") == 2, because: "recheck");
        Thread.Sleep(100);
        Assert.Equal(1, kit.Launcher.Count("parec"));
    }

    [Fact]
    public void SinkInputChurnIsIgnored()
    {
        using var kit = new LinuxAudioTestKit().HappyPulse();
        kit.Service.Start();

        kit.Launcher.Last("pactl subscribe")!.WriteLine("Event 'change' on sink-input #5");
        Thread.Sleep(FastTimings.DebounceMs * 5);

        Assert.Equal(1, kit.Launcher.Count("pactl info"));
    }

    [Fact]
    public void BurstOfEventsIsDebouncedIntoOneRecheck()
    {
        using var kit = new LinuxAudioTestKit(timings: FastTimings with { DebounceMs = 150 }).HappyPulse();
        kit.Service.Start();

        var watcher = kit.Launcher.Last("pactl subscribe")!;
        for (int i = 0; i < 5; i++) watcher.WriteLine("Event 'change' on server #4294967295");

        WaitUntil(() => kit.Launcher.Count("pactl info") >= 2, because: "one recheck");
        Thread.Sleep(300);
        Assert.Equal(2, kit.Launcher.Count("pactl info"));
    }

    [Fact]
    public void RecorderCrashRestartsImmediately()
    {
        using var kit = new LinuxAudioTestKit().HappyPulse();
        kit.Service.Start();

        kit.Launcher.Last("parec")!.Exit(1, "Stream error: Connection terminated");

        WaitUntil(() => kit.Launcher.Count("parec") == 2, because: "restart");
        WaitUntil(() => kit.Launcher.LiveProcesses.Count(p => p.Key == "parec") == 1, because: "new recorder alive");
        Assert.Equal(Capturing, kit.Service.Status);
        Assert.Equal(new[] { Capturing }, kit.EventList);
    }

    [Fact]
    public void FrozenRecorderIsReplaced()
    {
        using var kit = new LinuxAudioTestKit(timings: FastTimings with { RecorderStallMs = 150 });
        kit.Launcher.Script("pactl info", new FakeScript.ExitWith(0, Info()));
        kit.Launcher.Script("parec", new FakeScript.Stream(new byte[64]), new FakeScript.Stream());
        kit.Launcher.Script("pactl subscribe", new FakeScript.Stream());
        kit.Service.Start();
        var frozen = kit.Launcher.Last("parec")!; // alive, but sends nothing after its first bytes

        WaitUntil(() => kit.Launcher.Count("parec") == 2, because: "frozen recorder replaced");
        WaitUntil(() => kit.Launcher.LiveProcesses.Count(p => p.Key == "parec") == 1, because: "one live recorder");
        Assert.True(frozen.KillCount > 0);
        Assert.Equal(new[] { Capturing }, kit.EventList);
    }

    [Fact]
    public void RecorderThatNeverDeliveredIsNotTreatedAsFrozen()
    {
        using var kit = new LinuxAudioTestKit(timings: FastTimings with { RecorderStallMs = 50 });
        kit.Launcher.Script("pactl info", new FakeScript.ExitWith(0, Info()));
        kit.Launcher.Script("parec", new FakeScript.Stream());
        kit.Launcher.Script("pactl subscribe", new FakeScript.Stream());
        kit.Service.Start();

        Thread.Sleep(400);
        Assert.Equal(1, kit.Launcher.Count("parec"));
    }

    [Fact]
    public void RecorderSendingSilenceIsNotRestarted()
    {
        using var kit = new LinuxAudioTestKit(timings: FastTimings with { RecorderStallMs = 1000 }).HappyPulse();
        kit.Service.Start();
        var parec = kit.Launcher.Last("parec")!;

        for (int i = 0; i < 75; i++) { parec.WriteStdout(new byte[1920]); Thread.Sleep(20); }

        Assert.Equal(1, kit.Launcher.Count("parec"));
    }

    [Fact]
    public void ServerDownOnRestartRecoversPeriodically()
    {
        using var kit = new LinuxAudioTestKit();
        kit.Launcher.Script("pactl info",
            new FakeScript.ExitWith(0, Info()),
            new FakeScript.ExitWith(1, "", "Connection failure: Connection refused"),
            new FakeScript.ExitWith(1, "", "Connection failure: Connection refused"),
            new FakeScript.ExitWith(0, Info()));
        kit.Launcher.Script("parec", new FakeScript.Stream(new byte[64]));
        kit.Launcher.Script("pactl subscribe", new FakeScript.Stream());
        kit.Service.Start();

        kit.Launcher.Last("parec")!.Exit(1);

        WaitUntil(() => kit.EventList.Count >= 3, because: "unavailable then recovered");
        Assert.Equal(new[]
        {
            Capturing,
            AudioCaptureStatus.Unavailable(AudioUnavailableReason.AudioServiceUnavailable),
            Capturing,
        }, kit.EventList);
    }

    [Fact]
    public void RecorderFailingAgainIsDeviceLostThenRecovers()
    {
        using var kit = new LinuxAudioTestKit();
        kit.Launcher.Script("pactl info", new FakeScript.ExitWith(0, Info()));
        kit.Launcher.Script("parec",
            new FakeScript.Stream(new byte[64]),
            new FakeScript.ExitWith(1, "", "Stream error: Input/output error"),
            new FakeScript.Stream(new byte[64]));
        kit.Launcher.Script("pactl subscribe", new FakeScript.Stream());
        kit.Service.Start();

        kit.Launcher.Processes("parec")[0].Exit(1);

        WaitUntil(() => kit.EventList.Count >= 3, because: "device lost then recovered");
        Assert.Equal(new[]
        {
            Capturing,
            AudioCaptureStatus.Unavailable(AudioUnavailableReason.DeviceLost),
            Capturing,
        }, kit.EventList);
    }

    [Fact]
    public void WatcherExitMeansServerGone()
    {
        using var kit = new LinuxAudioTestKit(timings: FastTimings with { RecoveryIntervalMs = 60_000 }).HappyPulse();
        kit.Service.Start();
        var parec = kit.Launcher.Last("parec")!;

        kit.Launcher.Last("pactl subscribe")!.Exit(1, "Connection failure: Connection terminated");

        WaitUntil(() => kit.Service.Status.State == AudioCaptureState.Unavailable, because: "server gone");
        Assert.Equal(AudioCaptureStatus.Unavailable(AudioUnavailableReason.AudioServiceUnavailable), kit.Service.Status);
        Assert.True(parec.KillCount > 0);
    }

    [Fact]
    public void StopDuringRecoveryStopsRetrying()
    {
        using var kit = new LinuxAudioTestKit();
        kit.Launcher.Script("pactl info", new FakeScript.ExitWith(0, Info()), new FakeScript.ExitWith(1, "", "Connection refused"));
        kit.Launcher.Script("parec", new FakeScript.Stream(new byte[64]));
        kit.Launcher.Script("pactl subscribe", new FakeScript.Stream());
        kit.Service.Start();

        kit.Launcher.Last("parec")!.Exit(1);
        WaitUntil(() => kit.Service.Status.State == AudioCaptureState.Unavailable, because: "lost");
        kit.Service.Stop();
        int infoCalls = kit.Launcher.Count("pactl info");
        Thread.Sleep(FastTimings.RecoveryIntervalMs * 4);

        Assert.Equal(AudioCaptureStatus.Off, kit.Service.Status);
        Assert.Equal(infoCalls, kit.Launcher.Count("pactl info"));
        Assert.Empty(kit.Launcher.LiveProcesses);
    }

    [Fact]
    public void PipeWireBackendHasNoWatcher()
    {
        using var kit = new LinuxAudioTestKit(LinuxCaptureBackend.PipeWireNative);
        kit.Launcher.Script("pw-record", new FakeScript.Stream(new byte[64]));
        kit.Service.Start();

        Assert.DoesNotContain(kit.Launcher.Starts, s => s.Key.StartsWith("pactl"));
    }
}
