using System.Linq;
using FluentAssertions;
using ReControl.Desktop.Services.Audio;

namespace ReControl.Desktop.Tests.Services.Audio;

/// <summary>R48-09: one audio/pump entry per second, never per frame; audio/clock per minute.</summary>
public class AudioTelemetryTests
{
    [Fact]
    public void Pump_entries_are_per_second_and_frames_never_log()
    {
        var cap = new TestAudioCapture();
        var log = new CapturedLog();
        var clock = new ManualClock();
        var c = new AudioStreamController(cap, log.Log, _ => Task.CompletedTask, () => clock.Now,
            AudioHealTimings.Default with { TickMs = 0 }, a => a());
        c.SetEnabled(true);
        int linesBefore = log.Lines.Count;

        for (int s = 0; s < 3; s++)
        {
            for (int f = 0; f < 50; f++) { cap.Emit(); clock.Advance(20); }
            c.TickForTest();
        }

        var pump = log.Timings("audio", "pump").ToList();
        pump.Should().HaveCount(3);
        pump.Should().OnlyContain(t => t.ParamsText == "frames=50");
        log.Log.PeekTimingForTest().Count().Should().Be(3, "nothing is enqueued per frame");
        log.Lines.Count.Should().Be(linesBefore, "the frame path writes no log line");
    }

    [Fact]
    public void Clock_entry_every_minute_reports_samples_and_drift()
    {
        var cap = new TestAudioCapture();
        var log = new CapturedLog();
        var clock = new ManualClock();
        var c = new AudioStreamController(cap, log.Log, _ => Task.CompletedTask, () => clock.Now,
            AudioHealTimings.Default with { TickMs = 0 }, a => a());
        c.SetEnabled(true);

        for (int s = 0; s < 60; s++)
        {
            for (int f = 0; f < 50; f++) { cap.Emit(); clock.Advance(20); }
            c.TickForTest();
        }

        var entry = log.Timings("audio", "clock").Should().ContainSingle().Subject;
        entry.ParamsText.Should().Be("samples=2880000 wall_ms=60000 ppm=0");
    }
}
