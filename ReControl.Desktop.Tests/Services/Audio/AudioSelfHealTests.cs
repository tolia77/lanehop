using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using ReControl.Desktop.Services.Audio;

namespace ReControl.Desktop.Tests.Services.Audio;

/// <summary>R48-03: a capture that claims Capturing but sends no frames is restarted, within a budget.</summary>
public class AudioSelfHealTests
{
    private sealed class Rig
    {
        public TestAudioCapture Cap { get; } = new();
        public SignalRecorder Sig { get; } = new();
        public CapturedLog Log { get; } = new();
        public ManualClock Clock { get; } = new();
        public Queue<Action> Queued { get; } = new();
        public AudioStreamController C { get; }

        public Rig()
        {
            C = new AudioStreamController(Cap, Log.Log, Sig.Send, () => Clock.Now,
                AudioHealTimings.Default with { TickMs = 0 }, a => Queued.Enqueue(a));
        }

        /// <summary>Tick the monitor and run whatever it queued.</summary>
        public void Tick()
        {
            C.TickForTest();
            while (Queued.Count > 0) Queued.Dequeue()();
        }

        public int Restarts(string outcome) =>
            Log.Timings("audio", "self_heal").Count(t => t.ParamsText!.Contains($"outcome={outcome}"));
    }

    [Fact]
    public void No_restart_before_the_stall_threshold()
    {
        var r = new Rig();
        r.C.SetEnabled(true);
        r.Clock.Advance(1999);
        r.Tick();
        r.Cap.StartCount.Should().Be(1);
    }

    [Fact]
    public void Restarts_once_at_the_threshold_and_settles_when_frames_return()
    {
        var r = new Rig();
        r.C.SetEnabled(true);

        r.Clock.Advance(2000);
        r.Tick();
        r.Cap.StopCount.Should().Be(1);
        r.Cap.StartCount.Should().Be(2);
        r.Restarts("restarted").Should().Be(1);

        r.Cap.Emit();
        r.Clock.Advance(500);
        r.Tick();
        r.Cap.StartCount.Should().Be(2);
    }

    [Fact]
    public void Restart_is_queued_never_run_inline_from_the_tick_or_a_frame()
    {
        var r = new Rig();
        r.C.SetEnabled(true);
        r.Clock.Advance(2500);

        r.C.TickForTest();
        r.Cap.Emit();

        r.Cap.StartCount.Should().Be(1, "the restart waits for the worker");
        r.Queued.Should().HaveCount(1);
    }

    [Fact]
    public void Fourth_stall_inside_a_minute_exhausts_the_budget()
    {
        var r = new Rig();
        r.C.SetEnabled(true);

        for (int i = 0; i < 3; i++)
        {
            r.Clock.Advance(2000);
            r.Tick();
        }
        r.Cap.StartCount.Should().Be(4);

        r.Clock.Advance(2000);
        r.Tick();

        r.Cap.StartCount.Should().Be(4);
        r.Cap.FrameSubscriberCount.Should().Be(0);
        r.C.Enabled.Should().BeTrue();
        r.Sig.Statuses.Last().Should().Be("unavailable/error");
        r.Restarts("exhausted").Should().Be(1);
        r.Log.Lines.Count(l => l.Contains("self-heal budget exhausted")).Should().Be(1);

        r.Clock.Advance(5000);
        r.Tick();
        r.Cap.StartCount.Should().Be(4, "nothing is attached any more");
    }

    [Fact]
    public void Audio_start_after_exhaustion_reattaches()
    {
        var r = new Rig();
        r.C.SetEnabled(true);
        for (int i = 0; i < 4; i++) { r.Clock.Advance(2000); r.Tick(); }

        r.C.SetEnabled(true);

        r.Cap.FrameSubscriberCount.Should().Be(1);
        r.Cap.StartCount.Should().Be(5);
    }

    [Fact]
    public void Budget_refills_after_the_window()
    {
        var r = new Rig();
        r.C.SetEnabled(true);
        for (int i = 0; i < 3; i++) { r.Clock.Advance(2000); r.Tick(); }

        r.Clock.Advance(61_000);
        r.Tick();

        r.Cap.StartCount.Should().Be(5);
        r.Restarts("exhausted").Should().Be(0);
    }

    [Fact]
    public void Monitor_is_idle_while_the_capture_reports_unavailable()
    {
        var r = new Rig();
        r.C.SetEnabled(true);
        r.Cap.SetStatus(ReControl.Desktop.Services.Audio.AudioCaptureStatus.Unavailable(AudioUnavailableReason.AudioServiceUnavailable));

        r.Clock.Advance(10_000);
        r.Tick();

        r.Cap.StartCount.Should().Be(1);
    }
}
