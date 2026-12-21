using System;
using FluentAssertions;
using ReControl.Desktop.Services.Audio;

namespace ReControl.Desktop.Tests.Services.Audio;

/// <summary>R48-08: a fault on every frame must not become per-frame logging.</summary>
public class RateLimitedLogTests
{
    [Fact]
    public void First_failure_is_logged_with_the_exception_and_repeats_are_suppressed()
    {
        var log = new CapturedLog();
        var clock = new ManualClock();
        var limited = new RateLimitedLog(log.Log, () => clock.Now);

        limited.Error("audio.frame", "frame failed", new InvalidOperationException("boom-1"));
        for (int i = 0; i < 499; i++)
        {
            clock.Advance(10);
            limited.Error("audio.frame", "frame failed", new InvalidOperationException("boom"));
        }

        log.Count("ERROR").Should().Be(1);
        log.Lines.Should().ContainSingle(l => l.Contains("boom-1"));
        log.Count("WARN").Should().Be(0);
    }

    [Fact]
    public void After_the_window_a_summary_is_written_and_the_new_failure_is_logged()
    {
        var log = new CapturedLog();
        var clock = new ManualClock();
        var limited = new RateLimitedLog(log.Log, () => clock.Now);

        limited.Error("audio.frame", "frame failed", new InvalidOperationException("a"));
        for (int i = 0; i < 499; i++) limited.Error("audio.frame", "frame failed", new InvalidOperationException("a"));
        clock.Advance(30_000);
        limited.Error("audio.frame", "frame failed", new InvalidOperationException("b"));

        log.Count("WARN").Should().Be(1);
        log.Lines.Should().Contain(l => l.Contains("[WARN]") && l.Contains("suppressed 499"));
        log.Count("ERROR").Should().Be(2);
    }

    [Fact]
    public void Keys_are_limited_independently()
    {
        var log = new CapturedLog();
        var clock = new ManualClock();
        var limited = new RateLimitedLog(log.Log, () => clock.Now);

        limited.Error("wasapi.data", "data failed", new Exception("x"));
        limited.Error("wasapi.watchdog", "watchdog failed", new Exception("y"));
        limited.Error("wasapi.data", "data failed", new Exception("x"));

        log.Count("ERROR").Should().Be(2);
    }
}
