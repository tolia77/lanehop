using FluentAssertions;
using ReControl.Desktop.Services;

namespace ReControl.Desktop.Tests.Services;

public class FakeAudioCaptureServiceTests
{
    [Fact]
    public void SampleRate_and_Channels_match_48kHz_mono()
    {
        var fake = new FakeAudioCaptureService();
        fake.SampleRate.Should().Be(48000);
        fake.Channels.Should().Be(1);
    }

    [Fact]
    public void Start_emits_a_1920_byte_frame_via_OnAudioFrame()
    {
        using var fake = new FakeAudioCaptureService();
        var signal = new ManualResetEventSlim(false);
        byte[]? capturedBuffer = null;
        int capturedLength = 0;

        fake.OnAudioFrame += (buffer, length) =>
        {
            capturedBuffer = buffer;
            capturedLength = length;
            signal.Set();
        };

        fake.Start();
        var fired = signal.Wait(TimeSpan.FromSeconds(2));
        fake.Stop();

        fired.Should().BeTrue("OnAudioFrame must fire within 2 seconds of Start()");
        capturedBuffer.Should().NotBeNull();
        capturedLength.Should().Be(1920, "48kHz mono at 20ms cadence is 960 samples = 1920 s16le bytes");
    }

    [Fact]
    public void Default_mode_produces_at_least_one_non_zero_sample()
    {
        using var fake = new FakeAudioCaptureService(silent: false);
        var signal = new ManualResetEventSlim(false);
        byte[]? capturedBuffer = null;

        fake.OnAudioFrame += (buffer, _) =>
        {
            capturedBuffer = buffer;
            signal.Set();
        };

        fake.Start();
        signal.Wait(TimeSpan.FromSeconds(2)).Should().BeTrue();
        fake.Stop();

        capturedBuffer.Should().NotBeNull();
        capturedBuffer!.Should().Contain(b => b != 0, "the default sine tone must produce non-zero PCM bytes");
    }

    [Fact]
    public void Silent_mode_produces_an_all_zero_frame_of_the_same_length()
    {
        using var fake = new FakeAudioCaptureService(silent: true);
        var signal = new ManualResetEventSlim(false);
        byte[]? capturedBuffer = null;
        int capturedLength = 0;

        fake.OnAudioFrame += (buffer, length) =>
        {
            capturedBuffer = buffer;
            capturedLength = length;
            signal.Set();
        };

        fake.Start();
        signal.Wait(TimeSpan.FromSeconds(2)).Should().BeTrue();
        fake.Stop();

        capturedLength.Should().Be(1920);
        capturedBuffer.Should().NotBeNull();
        capturedBuffer!.Should().OnlyContain(b => b == 0, "silence mode (D-06) must emit all-zero PCM");
    }

    [Fact]
    public void Stop_sets_IsRunning_false_and_FramesEmitted_stops_advancing()
    {
        using var fake = new FakeAudioCaptureService();
        var signal = new ManualResetEventSlim(false);
        fake.OnAudioFrame += (_, _) => signal.Set();

        fake.Start();
        signal.Wait(TimeSpan.FromSeconds(2)).Should().BeTrue();
        fake.Stop();

        fake.IsRunning.Should().BeFalse();
        var framesAtStop = fake.FramesEmitted;

        // Give a generous window for any in-flight timer callback to (not) fire again.
        Thread.Sleep(100);

        fake.FramesEmitted.Should().Be(framesAtStop, "no further frames should be emitted after Stop()");
    }

    [Fact]
    public void Start_and_Stop_are_idempotent()
    {
        using var fake = new FakeAudioCaptureService();

        var act = () =>
        {
            fake.Start();
            fake.Start();
            fake.Stop();
            fake.Stop();
        };

        act.Should().NotThrow("Start()/Stop() must be idempotent per the IAudioCaptureService contract");
    }

    [Fact]
    public void Overlapping_ticks_keep_phase_and_frame_count_consistent()
    {
        // WR-02: System.Threading.Timer callbacks can overlap under GC pauses / pool
        // starvation. Each frame must consume exactly 960 phase samples and be counted once.
        using var fake = new FakeAudioCaptureService();
        fake.Start();

        Parallel.For(0, 8, _ =>
        {
            for (int i = 0; i < 500; i++) fake.EmitFrame();
        });

        fake.Stop();
        Thread.Sleep(50);

        fake.FramesEmitted.Should().BeGreaterThanOrEqualTo(4000);
        fake.PhaseSampleIndex.Should().Be(fake.FramesEmitted * 960,
            "every emitted frame advances the tone phase by exactly one frame of samples");
    }

    [Fact]
    public void Status_is_Off_before_Start_Capturing_after_Start_and_Off_after_Stop()
    {
        using var fake = new FakeAudioCaptureService();
        var seen = new List<ReControl.Desktop.Services.Audio.AudioCaptureStatus>();
        fake.StatusChanged += seen.Add;

        fake.Status.Should().Be(ReControl.Desktop.Services.Audio.AudioCaptureStatus.Off);
        fake.Start();
        fake.Status.Should().Be(ReControl.Desktop.Services.Audio.AudioCaptureStatus.Capturing);
        fake.Start(); // idempotent: no second transition
        fake.Stop();
        fake.Status.Should().Be(ReControl.Desktop.Services.Audio.AudioCaptureStatus.Off);

        seen.Should().Equal(
            ReControl.Desktop.Services.Audio.AudioCaptureStatus.Capturing,
            ReControl.Desktop.Services.Audio.AudioCaptureStatus.Off);
    }

    [Fact]
    public void Unavailable_mode_reports_no_device_and_emits_no_frames()
    {
        using var fake = new FakeAudioCaptureService(unavailable: true);
        var frames = 0;
        fake.OnAudioFrame += (_, _) => Interlocked.Increment(ref frames);

        fake.Start();
        Thread.Sleep(100);

        fake.Status.State.Should().Be(ReControl.Desktop.Services.Audio.AudioCaptureState.Unavailable);
        fake.Status.Reason.Should().Be(ReControl.Desktop.Services.Audio.AudioUnavailableReason.NoDevice);
        fake.Status.WireReason.Should().Be("no_device");
        frames.Should().Be(0);
        fake.IsRunning.Should().BeFalse();

        fake.Stop();
        fake.Status.Should().Be(ReControl.Desktop.Services.Audio.AudioCaptureStatus.Off);
    }
}
