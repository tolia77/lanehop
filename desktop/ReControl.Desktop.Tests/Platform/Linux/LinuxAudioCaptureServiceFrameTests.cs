using System;
using System.Linq;
using System.Threading;
using ReControl.Desktop.Platform.Linux.Audio;
using ReControl.Desktop.Services.Audio;
using ReControl.Desktop.Tests.Platform.Linux.Audio;
using Xunit;
using static ReControl.Desktop.Tests.Platform.Linux.LinuxAudioTestKit;

namespace ReControl.Desktop.Tests.Platform.Linux;

public class LinuxAudioCaptureServiceFrameTests
{
    private static byte[] Pattern(int length, int seed) =>
        Enumerable.Range(0, length).Select(i => (byte)((i * 7 + seed) % 251 + 1)).ToArray();

    private static bool IsSilence(byte[] frame) => frame.All(b => b == 0);

    [Fact]
    public void PipeReadsBecomeExactPassThroughFrames()
    {
        using var kit = new LinuxAudioTestKit();
        kit.Launcher.Script("pactl info", new FakeScript.ExitWith(0, Info()));
        kit.Launcher.Script("parec", new FakeScript.Stream());
        kit.Launcher.Script("pactl subscribe", new FakeScript.Stream());
        kit.Service.Start();
        Assert.Equal(AudioCaptureStatus.Capturing, kit.Service.Status);

        var a = Pattern(1000, 1);
        var b = Pattern(2840, 2);
        var parec = kit.Launcher.Last("parec")!;
        parec.WriteStdout(a);
        parec.WriteStdout(b);

        WaitUntil(() => kit.Frames.Count(f => !IsSilence(f)) >= 2, because: "two data frames");
        var data = kit.Frames.Where(f => !IsSilence(f)).ToArray();
        Assert.Equal(2, data.Length);
        Assert.All(data, f => Assert.Equal(PcmFrameAssembler.BytesPerFrame, f.Length));
        Assert.Equal(a.Concat(b).ToArray(), data[0].Concat(data[1]).ToArray());
    }

    [Fact]
    public void GapsAreFilledWithSilenceFrames()
    {
        using var kit = new LinuxAudioTestKit().HappyPulse();
        kit.Service.Start();

        WaitUntil(() => kit.Frames.Count >= 3, because: "silence frames after a 150 ms gap");
        Assert.All(kit.Frames, f =>
        {
            Assert.Equal(PcmFrameAssembler.BytesPerFrame, f.Length);
            Assert.True(IsSilence(f));
        });
    }

    [Fact]
    public void NoFramesAndNoProcessesAfterStop()
    {
        using var kit = new LinuxAudioTestKit().HappyPulse();
        kit.Service.Start();
        var parec = kit.Launcher.Last("parec")!;
        kit.Service.Stop();

        Assert.Equal(AudioCaptureStatus.Off, kit.Service.Status);
        Assert.Empty(kit.Launcher.LiveProcesses);

        int before = kit.Frames.Count;
        parec.WriteStdout(Pattern(3840, 3)); // late write after kill: must never surface
        Thread.Sleep(250);
        Assert.Equal(before, kit.Frames.Count);
    }

    [Fact]
    public void StopAndDisposeAreIdempotent()
    {
        var kit = new LinuxAudioTestKit().HappyPulse();
        kit.Service.Start();
        kit.Service.Stop();
        kit.Service.Stop();
        kit.Service.Dispose();
        kit.Dispose();

        Assert.Equal(new[] { AudioCaptureStatus.Capturing, AudioCaptureStatus.Off }, kit.EventList);
    }

    [Fact]
    public void ThrowingFrameHandlerDoesNotKillTheReader()
    {
        using var kit = new LinuxAudioTestKit(timings: FastTimings with { WatchdogTickMs = 60_000 });
        kit.Launcher.Script("pactl info", new FakeScript.ExitWith(0, Info()));
        kit.Launcher.Script("parec", new FakeScript.Stream());
        kit.Launcher.Script("pactl subscribe", new FakeScript.Stream());
        int calls = 0;
        kit.Service.OnAudioFrame += (_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1) throw new InvalidOperationException("handler bug");
        };
        kit.Service.Start();

        var parec = kit.Launcher.Last("parec")!;
        parec.WriteStdout(Pattern(PcmFrameAssembler.BytesPerFrame, 4));
        parec.WriteStdout(Pattern(PcmFrameAssembler.BytesPerFrame, 5));

        WaitUntil(() => Volatile.Read(ref calls) >= 2, because: "second frame after a throwing handler");
    }

    [Fact]
    public void ContractFormat()
    {
        using var kit = new LinuxAudioTestKit();
        Assert.Equal(48000, kit.Service.SampleRate);
        Assert.Equal(1, kit.Service.Channels);
    }
}
