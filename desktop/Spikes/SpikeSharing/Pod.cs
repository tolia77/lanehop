using System.Buffers.Binary;

/// <summary>Writes and reads the few PipeWire parameter objects ("pods") that a video reader needs.</summary>
internal static class Pod
{
    private const uint Id = 3, Int = 4, Rectangle = 10, Fraction = 11, Object = 15, Choice = 19;
    private const uint ChoiceRange = 1, ChoiceEnum = 3, ChoiceFlags = 4;

    public const uint Bgrx = 8, Bgra = 12;

    /// <summary>Uncompressed BGRx or BGRA of any size. No modifier, so shared memory is used.</summary>
    public static byte[] EnumFormat() => ObjectOf(0x40003, 3,
        Property(1, Scalar(Id, 2)),
        Property(2, Scalar(Id, 1)),
        Property(0x20001, ChoiceOf(ChoiceEnum, Id, [Bgrx], [Bgrx], [Bgra])),
        Property(0x20003, ChoiceOf(ChoiceRange, Rectangle, [1920, 1080], [1, 1], [16384, 16384])),
        Property(0x20004, ChoiceOf(ChoiceRange, Fraction, [60, 1], [0, 1], [1000, 1])));

    public static byte[] Buffers() => ObjectOf(0x40004, 5,
        Property(1, ChoiceOf(ChoiceRange, Int, [4], [2], [16])),
        Property(6, ChoiceOf(ChoiceFlags, Int, [(1 << 1) | (1 << 2)])));

    public static byte[] HeaderMeta() => ObjectOf(0x40005, 6,
        Property(1, Scalar(Id, 1)),
        Property(2, Scalar(Int, 32)));

    /// <summary>The first value of every property; a choice counts as its default.</summary>
    public static unsafe Dictionary<uint, uint[]> Read(byte* pod)
    {
        var result = new Dictionary<uint, uint[]>();
        uint size = *(uint*)pod;
        if (*(uint*)(pod + 4) != Object) return result;
        for (uint at = 16; at + 16 <= size + 8;)
        {
            uint key = *(uint*)(pod + at);
            byte* value = pod + at + 8;
            uint valueSize = *(uint*)value, type = *(uint*)(value + 4);
            byte* body = value + 8;
            uint bodySize = valueSize;
            if (type == Choice)
            {
                bodySize = *(uint*)(body + 8);
                body += 16;
            }
            var numbers = new uint[Math.Min(bodySize / 4, 2)];
            for (int i = 0; i < numbers.Length; i++) numbers[i] = ((uint*)body)[i];
            result[key] = numbers;
            at += 16 + ((valueSize + 7) & ~7u);
        }
        return result;
    }

    private static byte[] ObjectOf(uint type, uint id, params byte[][] properties) =>
        Wrap(Object, [.. Words(type, id), .. properties.SelectMany(p => p)]);

    private static byte[] Property(uint key, byte[] value) => [.. Words(key, 0), .. value];

    private static byte[] Scalar(uint type, uint value) => Wrap(type, Words(value));

    private static byte[] ChoiceOf(uint kind, uint type, params uint[][] values) =>
        Wrap(Choice, [.. Words(kind, 0, (uint)values[0].Length * 4, type), .. values.SelectMany(v => Words(v))]);

    private static byte[] Wrap(uint type, byte[] body) =>
        [.. Words((uint)body.Length, type), .. body, .. new byte[(8 - body.Length % 8) % 8]];

    private static byte[] Words(params uint[] words)
    {
        var bytes = new byte[words.Length * 4];
        for (int i = 0; i < words.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
        return bytes;
    }
}
