using System;
using NAudio.Wave;

namespace ReControl.Desktop.Services.Audio;

/// <summary>
/// Maps a WASAPI mix format onto the encodings <see cref="PcmFrameAssembler"/> accepts
/// (Phase 45 R45-02). Kept outside the Windows-only capture service because NAudio's format
/// types are cross-platform, so this is unit-testable on any OS.
/// </summary>
public static class WaveFormatMapping
{
    // KSDATAFORMAT_SUBTYPE_PCM / KSDATAFORMAT_SUBTYPE_IEEE_FLOAT.
    private static readonly Guid SubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid SubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");

    /// <summary>Returns the matching encoding, or null when the format is unsupported.</summary>
    public static PcmSampleEncoding? ToSampleEncoding(WaveFormat format)
    {
        bool isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat;
        bool isPcm = format.Encoding == WaveFormatEncoding.Pcm;

        if (format.Encoding == WaveFormatEncoding.Extensible && format is WaveFormatExtensible ext)
        {
            isFloat = ext.SubFormat == SubtypeIeeeFloat;
            isPcm = ext.SubFormat == SubtypePcm;
        }

        if (isFloat && format.BitsPerSample == 32) return PcmSampleEncoding.Float32;
        if (isPcm && format.BitsPerSample == 16) return PcmSampleEncoding.Int16;
        return null;
    }
}
