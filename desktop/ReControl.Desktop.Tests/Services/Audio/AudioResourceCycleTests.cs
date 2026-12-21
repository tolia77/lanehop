using System.Linq;
using FluentAssertions;
using ReControl.Desktop.Services;
using ReControl.Desktop.Services.Audio;
using ReControl.Desktop.Tests.Platform.Linux;

namespace ReControl.Desktop.Tests.Services.Audio;

/// <summary>R48-07 / SC-004: repeated cycles leave nothing subscribed, running or alive.</summary>
public class AudioResourceCycleTests
{
    [Fact]
    public void Enable_disable_cycles_leave_no_frame_subscriber()
    {
        var fake = new FakeAudioCaptureService();
        var c = new AudioStreamController(fake, new CapturedLog().Log, _ => Task.CompletedTask,
            timings: AudioHealTimings.Default with { TickMs = 0 });

        for (int i = 0; i < 25; i++)
        {
            c.SetEnabled(true);
            fake.IsRunning.Should().BeTrue();
            fake.FrameSubscriberCount.Should().Be(1);
            c.SetEnabled(false);
            fake.IsRunning.Should().BeFalse();
            fake.FrameSubscriberCount.Should().Be(0);
        }
    }

    [Fact]
    public void Connect_disconnect_cycles_leave_no_frame_subscriber()
    {
        var fake = new FakeAudioCaptureService();
        var c = new AudioStreamController(fake, new CapturedLog().Log, _ => Task.CompletedTask,
            timings: AudioHealTimings.Default with { TickMs = 0 });
        c.SetEnabled(true);

        for (int i = 0; i < 25; i++)
        {
            c.OnPeerDisconnected();
            fake.FrameSubscriberCount.Should().Be(0);
            fake.IsRunning.Should().BeFalse();
            c.OnPeerConnected();
            fake.FrameSubscriberCount.Should().Be(1);
        }
        c.Dispose();
        fake.FrameSubscriberCount.Should().Be(0);
    }

    [Fact]
    public void Linux_start_stop_cycles_kill_every_child_and_end_every_thread()
    {
        using var kit = new LinuxAudioTestKit().HappyPulse();

        for (int i = 0; i < 25; i++)
        {
            kit.Service.Start();
            kit.Service.Stop();
            kit.Service.LiveThreadCountForTest.Should().Be(0, $"cycle {i}");
        }

        kit.Launcher.LiveProcesses.Should().BeEmpty();
        kit.Launcher.Processes("parec").Should().OnlyContain(p => p.HasExited);
    }
}
