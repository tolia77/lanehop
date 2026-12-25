using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

namespace Desktop.Platform.Linux.Sharing;

/// <summary>Writes and reads the few parameter objects ("pods") that a PipeWire video reader needs.</summary>
internal static class PipeWirePods
{
    // Names and numbers from spa/utils/type.h, spa/pod/pod.h, spa/param/*.h.
    private const uint TypeId = 3, TypeInt = 4, TypeRectangle = 10, TypeFraction = 11, TypeObject = 15, TypeChoice = 19;
    private const uint ChoiceRange = 1, ChoiceEnum = 3, ChoiceFlags = 4;
    private const uint FormatObject = 0x40003, BuffersObject = 0x40004, MetaObject = 0x40005;
    private const uint EnumFormatParam = 3, BuffersParam = 5, MetaParam = 6;
    private const uint MediaType = 1, MediaSubtype = 2, Video = 2, Raw = 1;
    private const uint Bgrx = 8, Bgra = 12;

    public const uint FormatParam = 4;
    public const uint VideoSize = 0x20003;
    private const uint VideoFormat = 0x20001, VideoRate = 0x20004;

    public const uint HeaderMeta = 1;
    private const uint HeaderMetaSize = 32;

    /// <summary>
    /// Uncompressed pictures of any size, blue first. Names no buffer layout of a graphics card, so
    /// they come through ordinary shared memory.
    /// </summary>
    public static byte[] AcceptedFormats() => ObjectOf(FormatObject, EnumFormatParam,
        Property(MediaType, Scalar(TypeId, Video)),
        Property(MediaSubtype, Scalar(TypeId, Raw)),
        Property(VideoFormat, ChoiceOf(ChoiceEnum, TypeId, [Bgrx], [Bgrx], [Bgra])),
        Property(VideoSize, ChoiceOf(ChoiceRange, TypeRectangle, [1920, 1080], [1, 1], [16384, 16384])),
        Property(VideoRate, ChoiceOf(ChoiceRange, TypeFraction, [60, 1], [0, 1], [1000, 1])));

    /// <summary>A few buffers in memory that can be mapped: plain memory or a memory file.</summary>
    public static byte[] AcceptedBuffers() => ObjectOf(BuffersObject, BuffersParam,
        Property(1, ChoiceOf(ChoiceRange, TypeInt, [4], [2], [16])),
        Property(6, ChoiceOf(ChoiceFlags, TypeInt, [(1 << 1) | (1 << 2)])));

    /// <summary>Asks for the header that marks unusable buffers.</summary>
    public static byte[] WantedHeader() => ObjectOf(MetaObject, MetaParam,
        Property(1, Scalar(TypeId, HeaderMeta)),
        Property(2, Scalar(TypeInt, HeaderMetaSize)));

    /// <summary>The first two numbers of a property; the default one for a choice. Null when it is not there.</summary>
    public static unsafe (uint First, uint Second)? Read(byte* pod, uint wanted)
    {
        uint end = *(uint*)pod + 8;
        if (*(uint*)(pod + 4) != TypeObject) return null;
        for (uint at = 16; at + 16 <= end;)
        {
            uint key = *(uint*)(pod + at);
            byte* value = pod + at + 8;
            uint size = *(uint*)value, type = *(uint*)(value + 4);
            if (key == wanted)
            {
                byte* body = value + 8;
                uint bodySize = size;
                if (type == TypeChoice)
                {
                    bodySize = *(uint*)(body + 8);
                    body += 16;
                }
                return bodySize < 4 ? null : (*(uint*)body, bodySize < 8 ? 0 : *(uint*)(body + 4));
            }
            at += 16 + ((size + 7) & ~7u);
        }
        return null;
    }

    private static byte[] ObjectOf(uint type, uint id, params byte[][] properties) =>
        Wrap(TypeObject, [.. Words(type, id), .. properties.SelectMany(p => p)]);

    private static byte[] Property(uint key, byte[] value) => [.. Words(key, 0), .. value];

    private static byte[] Scalar(uint type, uint value) => Wrap(type, Words(value));

    /// <param name="values">The default one first.</param>
    private static byte[] ChoiceOf(uint kind, uint type, params uint[][] values) => Wrap(
        TypeChoice, [.. Words(kind, 0, (uint)values[0].Length * 4, type), .. values.SelectMany(v => Words(v))]);

    private static byte[] Wrap(uint type, byte[] body) =>
        [.. Words((uint)body.Length, type), .. body, .. new byte[(8 - body.Length % 8) % 8]];

    private static byte[] Words(params ReadOnlySpan<uint> words)
    {
        var bytes = new byte[words.Length * 4];
        for (int i = 0; i < words.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
        return bytes;
    }
}
