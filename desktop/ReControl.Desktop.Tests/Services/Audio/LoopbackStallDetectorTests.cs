using FluentAssertions;
using ReControl.Desktop.Services.Audio;

namespace ReControl.Desktop.Tests.Services.Audio;

/// <summary>
/// WASAPI loopback sends nothing during silence, so "no data" alone proves nothing. It is a
/// freeze only when the output meter shows sound for a while and still nothing arrives.
/// </summary>
public class LoopbackStallDetectorTests
{
    private const float Loud = 0.2f;
    private const int Tick = LoopbackStallDetector.CheckIntervalMs;

    private static List<long> Run(LoopbackStallDetector d, long from, long to, Func<long, float> peak, Func<long, bool>? data = null)
    {
        var stalls = new List<long>();
        for (long t = from; t <= to; t += Tick)
        {
            if (data?.Invoke(t) == true) d.NoteData();
            if (d.Check(t, peak(t))) stalls.Add(t);
        }
        return stalls;
    }

    [Fact]
    public void Sound_on_the_meter_without_data_is_a_stall_after_the_limit()
    {
        var stalls = Run(new LoopbackStallDetector(), 0, LoopbackStallDetector.StallMs, _ => Loud);
        stalls.Should().Equal(LoopbackStallDetector.StallMs);
    }

    [Fact]
    public void Silence_is_never_a_stall() =>
        Run(new LoopbackStallDetector(), 0, 600_000, _ => 0f).Should().BeEmpty();

    [Fact]
    public void Sound_with_data_is_never_a_stall() =>
        Run(new LoopbackStallDetector(), 0, 600_000, _ => Loud, _ => true).Should().BeEmpty();

    [Fact]
    public void A_meter_reading_left_over_from_the_end_of_a_sound_is_not_a_stall() =>
        Run(new LoopbackStallDetector(), 0, 60_000, t => t <= Tick ? Loud : 0f).Should().BeEmpty();

    [Fact]
    public void Restarts_are_limited_when_the_sound_can_never_be_captured()
    {
        // e.g. an exclusive-mode player: the meter moves, loopback delivers nothing.
        var stalls = Run(new LoopbackStallDetector(), 0, 600_000, _ => Loud);
        stalls.Should().HaveCount(LoopbackStallDetector.MaxRestarts);
    }

    [Fact]
    public void Data_after_a_restart_restores_the_allowance()
    {
        var d = new LoopbackStallDetector();
        Run(d, 0, 60_000, _ => Loud).Should().HaveCount(LoopbackStallDetector.MaxRestarts);
        d.NoteData();
        Run(d, 60_500, 120_000, _ => Loud).Should().HaveCount(LoopbackStallDetector.MaxRestarts);
    }
}
