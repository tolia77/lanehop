using FluentAssertions;
using ReControl.Desktop.Services.Audio;

namespace ReControl.Desktop.Tests.Services.Audio;

/// <summary>
/// Phase 45 R45-03: WASAPI loopback stops calling back while the machine is silent. The
/// watchdog decides when silence frames are due so the stream never stalls (ACAP-03).
/// </summary>
public class SilenceGapWatchdogTests
{
    [Fact]
    public void Nothing_is_due_before_the_gap_threshold()
    {
        var w = new SilenceGapWatchdog();
        w.Reset(1000);

        w.SilenceFramesDue(1000).Should().Be(0);
        w.SilenceFramesDue(1039).Should().Be(0);
    }

    [Fact]
    public void One_frame_is_due_at_the_threshold_then_one_per_frame_interval()
    {
        var w = new SilenceGapWatchdog(gapThresholdMs: 40, frameIntervalMs: 20);
        w.Reset(0);

        w.SilenceFramesDue(40).Should().Be(1);
        w.SilenceFramesDue(55).Should().Be(0);
        w.SilenceFramesDue(60).Should().Be(1);
        w.SilenceFramesDue(100).Should().Be(2);
    }

    [Fact]
    public void Data_arrival_resets_the_gap()
    {
        var w = new SilenceGapWatchdog();
        w.Reset(0);
        w.SilenceFramesDue(40).Should().Be(1);

        w.NoteData(50);

        w.SilenceFramesDue(80).Should().Be(0, "only 30 ms since the last data");
        w.SilenceFramesDue(90).Should().Be(1);
    }

    [Fact]
    public void A_long_stall_catches_up_with_a_bounded_burst()
    {
        var w = new SilenceGapWatchdog();
        w.Reset(0);

        w.SilenceFramesDue(2000).Should().Be(SilenceGapWatchdog.MaxCatchUpFrames);
        w.SilenceFramesDue(2020).Should().Be(1, "after catching up, cadence resumes from now");
    }
}
