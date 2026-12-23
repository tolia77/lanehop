using FluentAssertions;
using Desktop.Services;
using Desktop.Tests.Services.Display;

namespace Desktop.Tests.Services;

/// <summary>
/// D-11 constructor-injection seam: constructs WebRtcService directly with a
/// FakeAudioCaptureService and no peer connection, exercising SetAudioEnabled/AudioEnabled
/// in isolation. No FFmpeg is loaded on this path -- HandleOfferLockedAsync (where
/// FFmpegVideoEncoder/FFmpegVideoSource are instantiated) is never reached.
/// </summary>
public class WebRtcAudioEnableTests
{
    private static (WebRtcService service, FakeAudioCaptureService fake) BuildSubject()
    {
        var fake = new FakeAudioCaptureService();
        var service = new WebRtcService(
            new LogService("error"),
            _ => Task.CompletedTask,
            new ChangingDisplay(),
            audioCapture: fake);
        return (service, fake);
    }

    [Fact]
    public void Fresh_service_has_audio_off_by_default()
    {
        var (service, fake) = BuildSubject();

        service.AudioEnabled.Should().BeFalse("audio must be off by default (ACAP-04)");
        fake.IsRunning.Should().BeFalse();
    }

    [Fact]
    public void SetAudioEnabled_true_starts_the_fake_and_flips_AudioEnabled()
    {
        var (service, fake) = BuildSubject();

        service.SetAudioEnabled(true);

        service.AudioEnabled.Should().BeTrue();
        fake.IsRunning.Should().BeTrue();
    }

    [Fact]
    public void SetAudioEnabled_false_stops_the_fake_and_clears_AudioEnabled()
    {
        var (service, fake) = BuildSubject();

        service.SetAudioEnabled(true);
        service.SetAudioEnabled(false);

        service.AudioEnabled.Should().BeFalse();
        fake.IsRunning.Should().BeFalse();
    }

    [Fact]
    public void Stop_clears_remembered_audio_enabled_so_audio_does_not_resume_after_operator_leaves()
    {
        // D-07 landmine: "remembered on" must be cleared by webrtc.stop / Stop(), or audio
        // would silently resume for the next peer after the operator explicitly left the
        // session, regressing AUI-06.
        var (service, fake) = BuildSubject();

        service.SetAudioEnabled(true);
        service.Stop();

        service.AudioEnabled.Should().BeFalse("Stop() must clear the remembered audio-enable flag (D-07/AUI-06)");
        fake.IsRunning.Should().BeFalse();
    }

    [Fact]
    public void Dispose_clears_remembered_audio_enabled_and_stops_the_fake()
    {
        var (service, fake) = BuildSubject();

        service.SetAudioEnabled(true);
        service.Dispose();

        service.AudioEnabled.Should().BeFalse("Dispose() must clear the remembered audio-enable flag, mirroring Stop() (D-07)");
        fake.IsRunning.Should().BeFalse();
    }

    [Fact]
    public void SetAudioEnabled_true_twice_does_not_throw_and_leaves_the_fake_running_once()
    {
        var (service, fake) = BuildSubject();

        var act = () =>
        {
            service.SetAudioEnabled(true);
            service.SetAudioEnabled(true);
        };

        act.Should().NotThrow();
        service.AudioEnabled.Should().BeTrue();
        fake.IsRunning.Should().BeTrue();
    }

    [Fact]
    public void Connected_transition_does_not_start_the_pump_when_audio_is_disabled()
    {
        // WR-01: the connected handler must not decide on a stale _audioEnabled read made
        // outside _audioCaptureLock -- the enabled check belongs inside the locked start path.
        var (service, fake) = BuildSubject();

        service.SetAudioEnabled(true);
        service.SetAudioEnabled(false);
        service.ResumeAudioAfterConnect();

        fake.IsRunning.Should().BeFalse("a connected transition must honor a completed audio.stop");
    }

    [Fact]
    public void Connected_transition_resumes_the_pump_when_audio_is_remembered_enabled()
    {
        var (service, fake) = BuildSubject();

        service.SetAudioEnabled(true);
        service.ResumeAudioAfterConnect();

        fake.IsRunning.Should().BeTrue("D-07: remembered-enabled audio resumes after reconnect");
    }
}
