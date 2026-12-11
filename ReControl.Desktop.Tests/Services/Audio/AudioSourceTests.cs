using Concentus;
using Concentus.Structs;
using FluentAssertions;
using ReControl.Desktop.Services;
using SIPSorcery.Media;
using SIPSorceryMedia.Abstractions;

namespace ReControl.Desktop.Tests.Services.Audio;

/// <summary>
/// The WebRTC Opus format is always declared stereo (<c>opus/48000/2</c>), so SIPSorcery's
/// encoder treats its input as interleaved L/R. The capture contract is 48 kHz mono, 960
/// samples per 20 ms frame. Fed as-is, each packet carried only 10 ms of audio at double pitch
/// while the RTP timestamp advanced 20 ms — the browser concealed the other half, which was
/// heard as constant crackling on both the fake tone and real capture.
/// </summary>
public class AudioSourceTests
{
    private const int SamplesPerFrame = 960;
    private const double ToneHz = 440;

    private static short[] ToneFrame(int frameIndex)
    {
        var pcm = new short[SamplesPerFrame];
        for (int i = 0; i < pcm.Length; i++)
        {
            long n = (long)frameIndex * SamplesPerFrame + i;
            pcm[i] = (short)(8000 * Math.Sin(2 * Math.PI * ToneHz * n / 48000.0));
        }
        return pcm;
    }

    private static List<(uint Duration, byte[] Packet)> EncodeTone(int frames)
    {
        var packets = new List<(uint, byte[])>();
        using var source = new AudioSource();
        source.SetAudioSourceFormat(AudioCommonlyUsedFormats.OpusWebRTC);
        source.OnAudioSourceEncodedSample += (duration, sample) => packets.Add((duration, sample));

        for (int f = 0; f < frames; f++)
        {
            source.ExternalAudioSourceRawSample(AudioSamplingRatesEnum.Rate48kHz, 20, ToneFrame(f));
        }
        return packets;
    }

    [Fact]
    public void Each_packet_carries_the_full_20ms_its_rtp_duration_claims()
    {
        var packets = EncodeTone(5);

        packets.Should().HaveCount(5);
        foreach (var (duration, packet) in packets)
        {
            duration.Should().Be(SamplesPerFrame, "the RTP timestamp advances 20 ms per frame");
            OpusPacketInfo.GetNumSamples(packet.AsSpan(), 48000)
                .Should().Be(SamplesPerFrame, "the packet must hold the same 20 ms of audio");
        }
    }

    [Fact]
    public void Decoded_tone_keeps_its_pitch_on_both_channels()
    {
        const int frames = 25; // 500 ms
        var packets = EncodeTone(frames);

        var decoder = OpusCodecFactory.CreateDecoder(48000, 2);
        var left = new List<short>();
        var right = new List<short>();
        var pcm = new short[SamplesPerFrame * 2];
        foreach (var (_, packet) in packets)
        {
            int perChannel = decoder.Decode(packet.AsSpan(), pcm.AsSpan(), SamplesPerFrame, false);
            for (int i = 0; i < perChannel; i++)
            {
                left.Add(pcm[2 * i]);
                right.Add(pcm[2 * i + 1]);
            }
        }

        left.Should().HaveCount(frames * SamplesPerFrame, "500 ms in must decode to 500 ms out");

        // Skip the first 100 ms (codec warm-up), then count upward zero crossings over 400 ms:
        // a 440 Hz tone has 176; the stereo-misread bug produced roughly double.
        static int Crossings(List<short> s)
        {
            int count = 0;
            for (int i = 4800 + 1; i < s.Count; i++)
                if (s[i - 1] < 0 && s[i] >= 0) count++;
            return count;
        }

        Crossings(left).Should().BeInRange(170, 182);
        Crossings(right).Should().BeInRange(170, 182);
    }

    [Fact]
    public void Silence_still_produces_a_packet_every_frame_dtx_off()
    {
        // R48-06: continuous packets keep the browser's packetsReceived stall rule valid.
        using var source = new AudioSource();
        source.SetAudioSourceFormat(AudioCommonlyUsedFormats.OpusWebRTC);
        var sizes = new List<int>();
        source.OnAudioSourceEncodedSample += (_, sample) => sizes.Add(sample.Length);

        for (int f = 0; f < 100; f++)
            source.ExternalAudioSourceRawSample(AudioSamplingRatesEnum.Rate48kHz, 0, new short[SamplesPerFrame]);

        sizes.Should().HaveCount(100);
        sizes.Should().OnlyContain(n => n > 0);
    }

    [Theory]
    [InlineData(480)]
    [InlineData(960)]
    public void Rtp_duration_is_the_sample_count(int samples)
    {
        // R48-05: duration 0 is the normal path; RTP units == mono sample count at 48 kHz.
        using var source = new AudioSource();
        source.SetAudioSourceFormat(AudioCommonlyUsedFormats.OpusWebRTC);
        uint? duration = null;
        source.OnAudioSourceEncodedSample += (d, _) => duration = d;

        source.ExternalAudioSourceRawSample(AudioSamplingRatesEnum.Rate48kHz, 0, new short[samples]);

        duration.Should().Be((uint)samples);
        source.LastEncodedBytes.Should().BeGreaterThan(0);
    }
}
