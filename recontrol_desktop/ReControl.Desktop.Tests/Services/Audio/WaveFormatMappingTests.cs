using FluentAssertions;
using NAudio.Wave;
using ReControl.Desktop.Services.Audio;

namespace ReControl.Desktop.Tests.Services.Audio;

/// <summary>
/// Phase 45 R45-02: which WASAPI mix formats the assembler accepts. Anything else is
/// reported as Unavailable(UnsupportedFormat) by the Windows capture service.
/// </summary>
public class WaveFormatMappingTests
{
    [Fact]
    public void Ieee_float_32_maps_to_Float32() =>
        WaveFormatMapping.ToSampleEncoding(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2))
            .Should().Be(PcmSampleEncoding.Float32);

    [Fact]
    public void Pcm_16_maps_to_Int16() =>
        WaveFormatMapping.ToSampleEncoding(new WaveFormat(44100, 16, 2))
            .Should().Be(PcmSampleEncoding.Int16);

    [Fact]
    public void Extensible_float_32_maps_to_Float32() =>
        WaveFormatMapping.ToSampleEncoding(new WaveFormatExtensible(48000, 32, 2, useIeeeFloat: true, validBitsPerSample: 32, channelMask: 3))
            .Should().Be(PcmSampleEncoding.Float32);

    [Fact]
    public void Extensible_pcm_16_maps_to_Int16() =>
        WaveFormatMapping.ToSampleEncoding(new WaveFormatExtensible(48000, 16, 2, useIeeeFloat: false, validBitsPerSample: 16, channelMask: 3))
            .Should().Be(PcmSampleEncoding.Int16);

    [Fact]
    public void Pcm_24_is_unsupported() =>
        WaveFormatMapping.ToSampleEncoding(new WaveFormat(48000, 24, 2)).Should().BeNull();

    [Fact]
    public void Extensible_pcm_24_is_unsupported() =>
        WaveFormatMapping.ToSampleEncoding(new WaveFormatExtensible(48000, 24, 2, useIeeeFloat: false, validBitsPerSample: 24, channelMask: 3))
            .Should().BeNull();
}
