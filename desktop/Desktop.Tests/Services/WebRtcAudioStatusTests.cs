using System.Text.Json;
using FluentAssertions;
using Desktop.Services;
using Desktop.Services.Audio;
using Desktop.Services.Interfaces;
using Desktop.Tests.Services.Display;

namespace Desktop.Tests.Services;

/// <summary>
/// Phase 45 R45-06: WebRtcService relays capture status to the browser as
/// <c>webrtc.audio_status</c> (contracts/audio-commands.md).
/// </summary>
public class WebRtcAudioStatusTests
{
    private sealed class Recorder
    {
        private readonly List<string> _messages = new();
        public Func<string, Task> Send => m => { lock (_messages) _messages.Add(m); return Task.CompletedTask; };

        public List<(string State, string? Reason)> AudioStatuses()
        {
            lock (_messages)
            {
                return _messages
                    .Select(m => JsonDocument.Parse(m).RootElement)
                    .Where(r => r.GetProperty("command").GetString() == "webrtc.audio_status")
                    .Select(r =>
                    {
                        var p = r.GetProperty("payload");
                        string? reason = p.TryGetProperty("reason", out var rv) ? rv.GetString() : null;
                        return (p.GetProperty("state").GetString()!, reason);
                    })
                    .ToList();
            }
        }
    }

    /// <summary>Capture double whose status can be driven by the test.</summary>
    private sealed class ControllableCapture : IAudioCaptureService
    {
        public AudioCaptureStatus StartResult { get; set; } = AudioCaptureStatus.Capturing;
        public AudioCaptureStatus Status { get; private set; } = AudioCaptureStatus.Off;
        public int SampleRate => 48000;
        public int Channels => 1;
        public event Action<byte[], int>? OnAudioFrame { add { } remove { } }
        public event Action<AudioCaptureStatus>? StatusChanged;

        public void Start()
        {
            if (Status.State != AudioCaptureState.Off) return;
            Raise(StartResult);
        }

        public void Stop()
        {
            if (Status.State == AudioCaptureState.Off) return;
            Raise(AudioCaptureStatus.Off);
        }

        public void Raise(AudioCaptureStatus s)
        {
            Status = s;
            StatusChanged?.Invoke(s);
        }

        public void Dispose() { }
    }

    private static WebRtcService Build(Recorder r, IAudioCaptureService? capture) =>
        new(new LogService("error"), r.Send, new ChangingDisplay(), audioCapture: capture);

    [Fact]
    public void Enabling_with_a_working_source_reports_capturing()
    {
        var r = new Recorder();
        var service = Build(r, new FakeAudioCaptureService());

        service.SetAudioEnabled(true);

        r.AudioStatuses().Should().Equal(("capturing", (string?)null));
        service.Dispose();
    }

    [Fact]
    public void Enabling_with_an_unavailable_source_reports_the_reason()
    {
        var r = new Recorder();
        var service = Build(r, new FakeAudioCaptureService(unavailable: true));

        service.SetAudioEnabled(true);

        r.AudioStatuses().Should().Equal(("unavailable", "no_device"));
    }

    [Fact]
    public void Enabling_with_no_capture_service_reports_not_supported()
    {
        var r = new Recorder();
        var service = Build(r, capture: null);

        service.SetAudioEnabled(true);

        r.AudioStatuses().Should().Equal(("unavailable", "not_supported"));
    }

    [Fact]
    public void Disabling_reports_off_exactly_once()
    {
        var r = new Recorder();
        var service = Build(r, new ControllableCapture());

        service.SetAudioEnabled(true);
        service.SetAudioEnabled(false);

        r.AudioStatuses().Should().Equal(("capturing", (string?)null), ("off", (string?)null));
    }

    [Fact]
    public void Webrtc_stop_while_enabled_reports_off()
    {
        var r = new Recorder();
        var service = Build(r, new ControllableCapture());

        service.SetAudioEnabled(true);
        service.Stop();

        r.AudioStatuses().Last().Should().Be(("off", (string?)null));
    }

    [Fact]
    public void Webrtc_stop_while_disabled_sends_nothing()
    {
        var r = new Recorder();
        var service = Build(r, new ControllableCapture());

        service.Stop();

        r.AudioStatuses().Should().BeEmpty();
    }

    [Fact]
    public void Status_changes_while_enabled_are_forwarded()
    {
        var r = new Recorder();
        var capture = new ControllableCapture();
        var service = Build(r, capture);

        service.SetAudioEnabled(true);
        capture.Raise(AudioCaptureStatus.Unavailable(AudioUnavailableReason.DeviceLost));
        capture.Raise(AudioCaptureStatus.Capturing);

        r.AudioStatuses().Should().Equal(
            ("capturing", (string?)null),
            ("unavailable", "device_lost"),
            ("capturing", (string?)null));
    }

    [Fact]
    public void Status_changes_while_disabled_are_not_sent()
    {
        var r = new Recorder();
        var capture = new ControllableCapture();
        _ = Build(r, capture);

        capture.Raise(AudioCaptureStatus.Unavailable(AudioUnavailableReason.DeviceLost));

        r.AudioStatuses().Should().BeEmpty();
    }

    [Fact]
    public void Reconnect_resume_resends_the_current_status()
    {
        var r = new Recorder();
        var service = Build(r, new ControllableCapture());

        service.SetAudioEnabled(true);
        service.ResumeAudioAfterConnect();

        r.AudioStatuses().Should().Equal(("capturing", (string?)null), ("capturing", (string?)null));
    }

    [Fact]
    public void Reconnect_resume_while_disabled_sends_nothing()
    {
        var r = new Recorder();
        var service = Build(r, new ControllableCapture());

        service.ResumeAudioAfterConnect();

        r.AudioStatuses().Should().BeEmpty();
    }

    [Fact]
    public void Enabling_again_while_already_capturing_resends_the_current_status()
    {
        // Phase 47: the browser clears its status on every enable click and waits for a
        // fresh one; a desktop that was already capturing (flag survived from an earlier
        // session) must still answer, or the operator sees "remote machine did not respond".
        var r = new Recorder();
        var service = Build(r, new ControllableCapture());

        service.SetAudioEnabled(true);
        service.SetAudioEnabled(true);

        r.AudioStatuses().Should().Equal(("capturing", (string?)null), ("capturing", (string?)null));
    }

    [Fact]
    public void Enabling_again_while_unavailable_resends_the_reason()
    {
        var r = new Recorder();
        var capture = new ControllableCapture
        {
            StartResult = AudioCaptureStatus.Unavailable(AudioUnavailableReason.NoDevice),
        };
        var service = Build(r, capture);

        service.SetAudioEnabled(true);
        service.SetAudioEnabled(true);

        r.AudioStatuses().Should().Equal(("unavailable", "no_device"), ("unavailable", "no_device"));
    }

    // A status that did not get out

    private sealed class Link
    {
        public Recorder Received { get; } = new();
        public bool Down { get; set; }
        public Func<string, Task> Send => m =>
            Down ? Task.FromException(new InvalidOperationException("not subscribed")) : Received.Send(m);
    }

    private static WebRtcService Build(Link link, IAudioCaptureService capture) =>
        new(new LogService("error"), link.Send, new ChangingDisplay(), audioCapture: capture);

    [Fact]
    public async Task A_status_that_failed_to_send_is_sent_again_once_as_it_is_now()
    {
        var link = new Link();
        var capture = new ControllableCapture();
        using var service = Build(link, capture);
        service.SetAudioEnabled(true);
        link.Down = true;
        capture.Raise(AudioCaptureStatus.Unavailable(AudioUnavailableReason.DeviceLost));
        capture.Raise(AudioCaptureStatus.Unavailable(AudioUnavailableReason.NoDevice));
        link.Down = false;

        await service.ResendFailedStatusAsync();
        await service.ResendFailedStatusAsync();

        link.Received.AudioStatuses().Should().Equal(("capturing", (string?)null), ("unavailable", "no_device"));
    }

    [Fact]
    public async Task Switching_audio_off_while_the_channel_is_down_is_reported_later()
    {
        var link = new Link();
        using var service = Build(link, new ControllableCapture());
        service.SetAudioEnabled(true);
        link.Down = true;
        service.SetAudioEnabled(false);
        link.Down = false;

        await service.ResendFailedStatusAsync();

        link.Received.AudioStatuses().Should().Equal(("capturing", (string?)null), ("off", (string?)null));
    }

    [Fact]
    public async Task A_refusal_starts_nothing_and_is_sent_again_if_it_did_not_get_out()
    {
        var link = new Link { Down = true };
        using var service = Build(link, new ControllableCapture());
        service.RefuseAudio();
        link.Down = false;

        await service.ResendFailedStatusAsync();

        service.AudioEnabled.Should().BeFalse();
        link.Received.AudioStatuses().Should().Equal(("unavailable", "not_supported"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Nothing_is_sent_again_after_a_later_success_or_the_end_of_the_session(bool stopped)
    {
        var link = new Link { Down = true };
        var capture = new ControllableCapture();
        using var service = Build(link, capture);
        service.SetAudioEnabled(true);
        if (stopped) service.Stop();
        link.Down = false;
        if (!stopped) capture.Raise(AudioCaptureStatus.Unavailable(AudioUnavailableReason.DeviceLost));
        var before = link.Received.AudioStatuses().Count;

        await service.ResendFailedStatusAsync();

        link.Received.AudioStatuses().Should().HaveCount(before);
    }
}
