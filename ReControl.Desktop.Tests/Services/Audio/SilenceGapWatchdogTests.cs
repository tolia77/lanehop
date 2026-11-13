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
        var w = new SilenceGapWatchdog(gapThresholdMs: 40);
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
        var w = new SilenceGapWatchdog(gapThresholdMs: 40);
        w.Reset(0);
        w.SilenceFramesDue(40).Should().Be(1);

        w.NoteData(50);

        w.SilenceFramesDue(80).Should().Be(0, "only 30 ms since the last data");
        w.SilenceFramesDue(90).Should().Be(1);
    }

    [Fact]
    public void A_long_stall_catches_up_with_a_bounded_burst()
    {
        var w = new SilenceGapWatchdog(gapThresholdMs: 40);
        w.Reset(0);

        w.SilenceFramesDue(2000).Should().Be(SilenceGapWatchdog.MaxCatchUpFrames);
        w.SilenceFramesDue(2020).Should().Be(1, "after catching up, cadence resumes from now");
    }

    // NAudio's WasapiLoopbackCapture runs in polling mode (useEventSync: false) with a 100 ms
    // buffer: one DataAvailable roughly every 50 ms, later under load or in a VM. A threshold
    // shorter than that cadence inserted ~20 ms of silence between real chunks — ~40% extra
    // audio, heard as slow, choppy sound with ever-growing latency.
    private static readonly int[] LoopbackPollGapsMs = { 50, 50, 60, 90, 50, 120, 50 };

    private static int SimulateLoopback(SilenceGapWatchdog w, long dataUntilMs, long runUntilMs)
    {
        w.Reset(0);
        int silence = 0;
        long nextData = 0;
        int gi = 0;
        // Windows timer granularity is ~15.6 ms; tick at 16 ms.
        for (long t = 0; t <= runUntilMs; t += 16)
        {
            while (nextData <= t && nextData <= dataUntilMs)
            {
                w.NoteData(nextData);
                nextData += LoopbackPollGapsMs[gi++ % LoopbackPollGapsMs.Length];
            }
            silence += w.SilenceFramesDue(t);
        }
        return silence;
    }

    [Fact]
    public void Default_threshold_never_fires_between_loopback_polls_while_audio_plays()
    {
        var w = new SilenceGapWatchdog();

        SimulateLoopback(w, dataUntilMs: 10_000, runUntilMs: 10_000)
            .Should().Be(0, "real audio is flowing; every inserted frame adds 20 ms of latency");
    }

    [Fact]
    public void Default_threshold_still_fills_real_silence()
    {
        var w = new SilenceGapWatchdog();

        // Data stops at 1 s; by 3 s about (3000 - 1000 - threshold) / 20 frames are due.
        int expected = (int)((3000 - 1000 - SilenceGapWatchdog.DefaultGapThresholdMs) / 20);
        SimulateLoopback(w, dataUntilMs: 1000, runUntilMs: 3000)
            .Should().BeInRange(expected - 3, expected + 3);
    }

    [Fact]
    public void Default_threshold_exceeds_the_loopback_buffer()
    {
        SilenceGapWatchdog.DefaultGapThresholdMs.Should().BeGreaterThan(100,
            "NAudio's loopback buffer is 100 ms; no real gap between polls can be longer");
    }
}
