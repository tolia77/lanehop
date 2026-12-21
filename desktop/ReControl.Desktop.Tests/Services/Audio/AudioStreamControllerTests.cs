using FluentAssertions;
using ReControl.Desktop.Services;
using ReControl.Desktop.Services.Audio;
using SIPSorceryMedia.Abstractions;

namespace ReControl.Desktop.Tests.Services.Audio;

/// <summary>Controller surface from contracts/audio-reliability.md (Phase 48, R48-01).</summary>
public class AudioStreamControllerTests
{
    private static readonly AudioHealTimings NoTimer = AudioHealTimings.Default with { TickMs = 0 };

    private static (AudioStreamController c, TestAudioCapture cap, SignalRecorder sig, CapturedLog log) Build()
    {
        var cap = new TestAudioCapture();
        var sig = new SignalRecorder();
        var log = new CapturedLog();
        var c = new AudioStreamController(cap, log.Log, sig.Send, timings: NoTimer);
        return (c, cap, sig, log);
    }

    [Fact]
    public void Fresh_controller_is_off_and_idle()
    {
        var (c, cap, _, _) = Build();
        c.Enabled.Should().BeFalse();
        cap.StartCount.Should().Be(0);
        cap.FrameSubscriberCount.Should().Be(0);
    }

    [Fact]
    public void Enable_starts_the_pump_and_relays_capturing()
    {
        var (c, cap, sig, _) = Build();
        c.SetEnabled(true);
        c.Enabled.Should().BeTrue();
        cap.StartCount.Should().Be(1);
        cap.FrameSubscriberCount.Should().Be(1);
        sig.Statuses.Should().Equal("capturing");
    }

    [Fact]
    public void Disconnect_keeps_intent_and_leaves_no_frame_subscriber_then_connect_resumes()
    {
        var (c, cap, _, _) = Build();
        c.SetEnabled(true);

        c.OnPeerDisconnected();
        c.Enabled.Should().BeTrue("D-07: intent survives a disconnect");
        cap.FrameSubscriberCount.Should().Be(0);
        cap.StopCount.Should().Be(1);

        c.OnPeerConnected();
        cap.StartCount.Should().Be(2);
        cap.FrameSubscriberCount.Should().Be(1);
    }

    [Fact]
    public void Reset_clears_intent_and_sends_exactly_one_off()
    {
        var (c, cap, sig, _) = Build();
        c.SetEnabled(true);
        c.Reset();
        c.Reset();
        c.Enabled.Should().BeFalse();
        cap.FrameSubscriberCount.Should().Be(0);
        sig.Statuses.Should().Equal("capturing", "off");
    }

    [Fact]
    public void Dispose_sends_nothing_and_unsubscribes_status()
    {
        var (c, cap, sig, _) = Build();
        c.SetEnabled(true);
        c.Dispose();
        c.Enabled.Should().BeFalse();
        cap.StatusSubscriberCount.Should().Be(0);
        cap.FrameSubscriberCount.Should().Be(0);
        sig.Statuses.Should().Equal("capturing");
    }

    [Fact]
    public void After_DetachSource_frames_reach_no_encoder()
    {
        var (c, cap, _, _) = Build();
        using var source = new AudioSource();
        source.SetAudioSourceFormat(AudioCommonlyUsedFormats.OpusWebRTC);
        int encoded = 0;
        source.OnAudioSourceEncodedSample += (_, _) => encoded++;

        c.AttachSource(source);
        c.SetEnabled(true);
        cap.Emit();
        encoded.Should().Be(1);

        c.DetachSource();
        cap.Emit();
        encoded.Should().Be(1);
    }

    [Theory]
    [InlineData(44100, 1)]
    [InlineData(48000, 2)]
    public void A_capture_breaking_the_48k_mono_contract_is_refused(int rate, int channels)
    {
        var (c, cap, sig, _) = Build();
        cap.SampleRate = rate;
        cap.Channels = channels;

        c.SetEnabled(true);

        cap.StartCount.Should().Be(0);
        cap.FrameSubscriberCount.Should().Be(0);
        sig.Statuses.Should().Equal("unavailable/unsupported_format");
    }

    [Fact]
    public void A_throwing_start_is_reported_as_error_not_thrown()
    {
        var (c, cap, sig, _) = Build();
        cap.ThrowOnStart = true;

        var act = () => c.SetEnabled(true);

        act.Should().NotThrow();
        cap.FrameSubscriberCount.Should().Be(0);
        sig.Statuses.Should().Equal("unavailable/error");
        c.Enabled.Should().BeTrue("intent is kept so a later audio.start retries");
    }
}
