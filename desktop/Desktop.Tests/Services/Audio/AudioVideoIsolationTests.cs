using FluentAssertions;
using Desktop.Services;
using Desktop.Tests.Services.Display;

namespace Desktop.Tests.Services.Audio;

/// <summary>R48-02: an audio failure must never skip video teardown (and never throw out).</summary>
public class AudioVideoIsolationTests
{
    private static (WebRtcService s, TestAudioCapture cap, CapturedLog log) Build()
    {
        var cap = new TestAudioCapture { ThrowOnStart = true, ThrowOnStop = true };
        var log = new CapturedLog();
        var s = new WebRtcService(log.Log, _ => Task.CompletedTask, new ChangingDisplay(), audioCapture: cap);
        return (s, cap, log);
    }

    [Fact]
    public void Audio_api_never_throws_with_a_throwing_capture()
    {
        var (s, _, _) = Build();

        var act = () =>
        {
            s.SetAudioEnabled(true);
            s.ResumeAudioAfterConnect();
            s.SetAudioEnabled(false);
            s.SetAudioEnabled(true);
            s.Stop();
            s.Dispose();
        };

        act.Should().NotThrow();
    }

    [Fact]
    public void Repeated_start_failures_log_once_per_call_site()
    {
        var (s, _, log) = Build();
        for (int i = 0; i < 20; i++) s.SetAudioEnabled(true);

        log.Count("ERROR").Should().Be(1);
    }

    [Fact]
    public void Video_teardown_still_runs_when_audio_stop_throws()
    {
        var (s, cap, _) = Build();
        cap.ThrowOnStart = false; // let the pump attach so Stop() has something to stop
        s.SetAudioEnabled(true);

        s.Stop();

        s.VideoTeardownRanForTest.Should().BeTrue();
    }
}
