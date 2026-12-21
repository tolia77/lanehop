using System;
using System.Buffers.Binary;
using Concentus;

namespace ReControl.Desktop.Services.Audio;

/// <summary>Sample encoding of the interleaved PCM pushed into <see cref="PcmFrameAssembler"/>.</summary>
public enum PcmSampleEncoding
{
    Float32,
    Int16,
}

/// <summary>
/// Converts captured PCM in an arbitrary device format into the
/// <see cref="Interfaces.IAudioCaptureService"/> contract: 48 kHz mono s16le, delivered as exact
/// 960-sample (20 ms, 1920-byte) frames — the only frame size the Opus path is fed
/// (Phase 45 R45-02). Pipeline: decode → downmix (channel average) → resample (Concentus, only
/// when the source rate is not 48 kHz) → clamp → frame. Leftover samples carry over between
/// pushes. Pure and OS-independent; not thread-safe (callers serialize pushes).
/// </summary>
public sealed class PcmFrameAssembler : IDisposable
{
    public const int OutputSampleRate = 48000;
    public const int SamplesPerFrame = 960;
    public const int BytesPerFrame = SamplesPerFrame * 2;

    private const int ResamplerQuality = 5; // Speex scale 0-10; 5 is the usual VoIP default.

    private readonly int _channels;
    private readonly PcmSampleEncoding _encoding;
    private readonly int _bytesPerSample;
    private readonly int _blockAlign;
    private readonly IResampler? _resampler;

    // Partial input block (bytes) left over when a push is not block-aligned.
    private readonly byte[] _pendingBytes;
    private int _pendingByteCount;

    // Mono 48 kHz float samples waiting to fill a frame.
    private float[] _outBuffer = new float[SamplesPerFrame * 4];
    private int _outCount;

    private float[] _monoScratch = Array.Empty<float>();
    private float[] _resampleScratch = Array.Empty<float>();
    private readonly byte[] _frame = new byte[BytesPerFrame];

    public PcmFrameAssembler(int sourceRate, int sourceChannels, PcmSampleEncoding encoding)
    {
        if (sourceRate <= 0) throw new ArgumentException("Sample rate must be positive.", nameof(sourceRate));
        if (sourceChannels <= 0) throw new ArgumentException("Channel count must be positive.", nameof(sourceChannels));
        if (!Enum.IsDefined(encoding)) throw new ArgumentException($"Unsupported sample encoding {encoding}.", nameof(encoding));

        _channels = sourceChannels;
        _encoding = encoding;
        _bytesPerSample = encoding == PcmSampleEncoding.Float32 ? 4 : 2;
        _blockAlign = _bytesPerSample * sourceChannels;
        _pendingBytes = new byte[_blockAlign];

        if (sourceRate != OutputSampleRate)
        {
            _resampler = ResamplerFactory.CreateResampler(1, sourceRate, OutputSampleRate, ResamplerQuality, null);
        }
    }

    /// <summary>
    /// Pushes interleaved PCM. <paramref name="onFrame"/> is invoked once per completed frame
    /// with a 1920-byte buffer that is reused afterwards — copy it if you keep it.
    /// </summary>
    public void Push(ReadOnlySpan<byte> data, Action<byte[]> onFrame)
    {
        // Complete a block left over from the previous push.
        if (_pendingByteCount > 0)
        {
            int need = _blockAlign - _pendingByteCount;
            int take = Math.Min(need, data.Length);
            data[..take].CopyTo(_pendingBytes.AsSpan(_pendingByteCount));
            _pendingByteCount += take;
            data = data[take..];
            if (_pendingByteCount < _blockAlign) return;

            ProcessBlocks(_pendingBytes, onFrame);
            _pendingByteCount = 0;
        }

        int alignedLength = data.Length - data.Length % _blockAlign;
        if (alignedLength > 0) ProcessBlocks(data[..alignedLength], onFrame);

        var tail = data[alignedLength..];
        tail.CopyTo(_pendingBytes);
        _pendingByteCount = tail.Length;
    }

    /// <summary>Discards any partially assembled frame and resampler history.</summary>
    public void Reset()
    {
        _pendingByteCount = 0;
        _outCount = 0;
        _resampler?.ResetMem();
    }

    public void Dispose() => _resampler?.Dispose();

    private void ProcessBlocks(ReadOnlySpan<byte> blocks, Action<byte[]> onFrame)
    {
        int frames = blocks.Length / _blockAlign;
        EnsureCapacity(ref _monoScratch, frames);

        for (int f = 0; f < frames; f++)
        {
            float sum = 0;
            int baseOffset = f * _blockAlign;
            for (int c = 0; c < _channels; c++)
            {
                var sampleBytes = blocks.Slice(baseOffset + c * _bytesPerSample, _bytesPerSample);
                sum += _encoding == PcmSampleEncoding.Float32
                    ? BinaryPrimitives.ReadSingleLittleEndian(sampleBytes)
                    : BinaryPrimitives.ReadInt16LittleEndian(sampleBytes) / 32767f; // symmetric with the 32767 scale on output, so Int16 round-trips exactly
            }
            _monoScratch[f] = sum / _channels;
        }

        if (_resampler == null)
        {
            Append(_monoScratch.AsSpan(0, frames));
        }
        else
        {
            // Output can exceed input by the rate ratio plus a little resampler slack.
            EnsureCapacity(ref _resampleScratch, frames * 2 + 64);
            int inLen = frames;
            int outLen = _resampleScratch.Length;
            _resampler.ProcessInterleaved(_monoScratch.AsSpan(0, frames), ref inLen, _resampleScratch.AsSpan(), ref outLen);
            Append(_resampleScratch.AsSpan(0, outLen));
        }

        EmitFrames(onFrame);
    }

    private void Append(ReadOnlySpan<float> samples)
    {
        if (_outCount + samples.Length > _outBuffer.Length)
        {
            Array.Resize(ref _outBuffer, Math.Max(_outBuffer.Length * 2, _outCount + samples.Length));
        }
        samples.CopyTo(_outBuffer.AsSpan(_outCount));
        _outCount += samples.Length;
    }

    private void EmitFrames(Action<byte[]> onFrame)
    {
        int offset = 0;
        while (_outCount - offset >= SamplesPerFrame)
        {
            for (int i = 0; i < SamplesPerFrame; i++)
            {
                float scaled = MathF.Round(_outBuffer[offset + i] * 32767f);
                short s = (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(_frame.AsSpan(i * 2, 2), s);
            }
            offset += SamplesPerFrame;
            onFrame(_frame);
        }

        if (offset > 0)
        {
            _outBuffer.AsSpan(offset, _outCount - offset).CopyTo(_outBuffer);
            _outCount -= offset;
        }
    }

    private static void EnsureCapacity(ref float[] buffer, int length)
    {
        if (buffer.Length < length) buffer = new float[length];
    }
}
