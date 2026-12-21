using FluentAssertions;
using ReControl.Desktop.Services.Audio;

namespace ReControl.Desktop.Tests.Services.Audio;

/// <summary>
/// Phase 45 R45-02: the assembler turns the WASAPI mix format into the IAudioCaptureService
/// contract — 48 kHz mono s16le in exact 960-sample / 1920-byte frames.
/// </summary>
public class PcmFrameAssemblerTests
{
    private const int FrameBytes = 1920;

    private static byte[] Float32Interleaved(int frames, int channels, Func<int, int, float> sample)
    {
        var bytes = new byte[frames * channels * 4];
        for (int f = 0; f < frames; f++)
            for (int c = 0; c < channels; c++)
                BitConverter.TryWriteBytes(bytes.AsSpan((f * channels + c) * 4, 4), sample(f, c));
        return bytes;
    }

    private static byte[] Int16Mono(short[] samples)
    {
        var bytes = new byte[samples.Length * 2];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static short[] Samples(byte[] frame)
    {
        var s = new short[frame.Length / 2];
        Buffer.BlockCopy(frame, 0, s, 0, frame.Length);
        return s;
    }

    [Fact]
    public void Float32_stereo_48k_downmixes_by_average_into_one_exact_frame()
    {
        var assembler = new PcmFrameAssembler(48000, 2, PcmSampleEncoding.Float32);
        var frames = new List<byte[]>();
        var packet = Float32Interleaved(480, 2, (_, c) => c == 0 ? 0.5f : 0.25f);

        assembler.Push(packet, f => frames.Add(f.ToArray()));
        frames.Should().BeEmpty("480 samples is only half a 20 ms frame");
        assembler.Push(packet, f => frames.Add(f.ToArray()));

        frames.Should().HaveCount(1);
        frames[0].Should().HaveCount(FrameBytes);
        Samples(frames[0]).Should().OnlyContain(s => Math.Abs(s - 12288) <= 1, "mono = (0.5 + 0.25) / 2 = 0.375 of full scale");
    }

    [Fact]
    public void Float32_stereo_44k1_resamples_to_48k_frames()
    {
        var assembler = new PcmFrameAssembler(44100, 2, PcmSampleEncoding.Float32);
        var frames = new List<byte[]>();

        // 1 s of a 440 Hz tone, delivered in ~10 ms WASAPI-sized packets.
        for (int p = 0; p < 100; p++)
        {
            int offset = p * 441;
            var packet = Float32Interleaved(441, 2, (f, _) => 0.5f * MathF.Sin(2 * MathF.PI * 440 * (offset + f) / 44100f));
            assembler.Push(packet, f => frames.Add(f.ToArray()));
        }

        frames.Count.Should().BeInRange(48, 50, "1 s at 48 kHz is 50 frames, minus resampler latency");
        frames.Should().OnlyContain(f => f.Length == FrameBytes);
        frames.SelectMany(Samples).Max().Should().BeGreaterThan(10000, "the tone must survive resampling");
    }

    [Fact]
    public void Int16_mono_48k_passes_samples_through_unchanged()
    {
        var assembler = new PcmFrameAssembler(48000, 1, PcmSampleEncoding.Int16);
        var input = Enumerable.Range(0, 960).Select(i => (short)(i * 30 - 14000)).ToArray();
        input[0] = short.MaxValue;
        input[1] = short.MinValue + 1;
        input[2] = -1;
        byte[]? frame = null;

        assembler.Push(Int16Mono(input), f => frame = f.ToArray());

        frame.Should().NotBeNull();
        Samples(frame!).Should().Equal(input);
    }

    [Fact]
    public void Float_values_beyond_full_scale_are_clamped()
    {
        var assembler = new PcmFrameAssembler(48000, 1, PcmSampleEncoding.Float32);
        byte[]? frame = null;
        var packet = Float32Interleaved(960, 1, (f, _) => f % 2 == 0 ? 1.5f : -1.5f);

        assembler.Push(packet, f => frame = f.ToArray());

        var s = Samples(frame!);
        s[0].Should().Be(short.MaxValue);
        s[1].Should().Be(short.MinValue);
    }

    [Fact]
    public void Leftover_samples_carry_over_between_pushes()
    {
        var assembler = new PcmFrameAssembler(48000, 1, PcmSampleEncoding.Int16);
        var frames = 0;

        assembler.Push(Int16Mono(new short[700]), _ => frames++);
        frames.Should().Be(0);
        assembler.Push(Int16Mono(new short[260]), _ => frames++);
        frames.Should().Be(1);
    }

    [Fact]
    public void Reset_discards_partial_frames()
    {
        var assembler = new PcmFrameAssembler(48000, 1, PcmSampleEncoding.Int16);
        var frames = 0;

        assembler.Push(Int16Mono(new short[700]), _ => frames++);
        assembler.Reset();
        assembler.Push(Int16Mono(new short[260]), _ => frames++);

        frames.Should().Be(0);
    }

    [Theory]
    [InlineData(0, 2, PcmSampleEncoding.Float32)]
    [InlineData(48000, 0, PcmSampleEncoding.Float32)]
    [InlineData(48000, 2, (PcmSampleEncoding)99)]
    public void Invalid_construction_throws(int rate, int channels, PcmSampleEncoding encoding)
    {
        var act = () => new PcmFrameAssembler(rate, channels, encoding);
        act.Should().Throw<ArgumentException>();
    }
}
