using System.Buffers.Binary;

namespace HelperProtocol;

public enum RequestKind : ushort
{
    /// <summary>Only asks whether the caller would be served. Leaves the graphics card alone.</summary>
    Check = 1,

    /// <summary>Asks for the buffers of the picture that is on the screen now.</summary>
    Picture = 2,
}

public enum ReplyStatus : ushort
{
    /// <summary>Granted. The answer to <see cref="RequestKind.Picture"/> carries a picture.</summary>
    Ok = 0,

    /// <summary>No monitor is showing anything.</summary>
    NoPicture = 1,

    /// <summary>The buffers cannot be taken from this graphics card.</summary>
    Unreadable = 2,

    /// <summary>The caller is not the installed app.</summary>
    OtherProgram = 3,

    /// <summary>The caller's user is not the one in front of the screen.</summary>
    OtherUser = 4,

    /// <summary>The caller speaks another version of this protocol.</summary>
    OtherVersion = 5,
}

/// <summary>How a layer covers the ones below it.</summary>
public enum LayerBlend : ushort
{
    /// <summary>The colors are already multiplied by the transparency.</summary>
    Premultiplied = 0,

    /// <summary>The colors still have to be multiplied by the transparency.</summary>
    Coverage = 1,

    /// <summary>The transparency of single pixels is ignored.</summary>
    Opaque = 2,
}

/// <summary>Part of a buffer, in 1/65536 of a pixel.</summary>
public readonly record struct SourceArea(uint X, uint Y, uint Width, uint Height);

/// <summary>Place on the screen in pixels. Can reach over its edges.</summary>
public readonly record struct TargetArea(int X, int Y, int Width, int Height);

/// <summary>One memory plane of a buffer.</summary>
public readonly record struct BufferPlane(int Descriptor, uint Offset, uint Pitch);

/// <summary>One hardware layer: a graphics buffer and how it is shown.</summary>
/// <param name="Format">DRM FourCC code.</param>
/// <param name="Modifier">DRM format modifier, or <see cref="NoModifier"/>.</param>
/// <param name="Alpha">Transparency of the whole layer; 65535 is opaque.</param>
public sealed record Layer(
    uint BufferWidth, uint BufferHeight, uint Format, ulong Modifier,
    SourceArea Source, TargetArea Target, ushort Alpha, LayerBlend Blend,
    IReadOnlyList<BufferPlane> Planes)
{
    /// <summary>The driver did not say how the buffer is laid out.</summary>
    public const ulong NoModifier = 0x00FFFFFFFFFFFFFF;
}

/// <summary>What one monitor shows. Owns the descriptors of its layers.</summary>
/// <param name="RenderNode">Number N of /dev/dri/renderDN on the same graphics card.</param>
/// <param name="Layers">From the lowest to the highest.</param>
public sealed record Picture(int Width, int Height, uint RenderNode, IReadOnlyList<Layer> Layers) : IDisposable
{
    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var layer in Layers)
            foreach (var plane in layer.Planes)
                HelperSocket.CloseDescriptor(plane.Descriptor);
    }
}

/// <summary>
/// Layout of the messages. Every message starts with the version and one more 16-bit number, in all
/// versions, so that both sides can always tell a mismatch. Descriptors travel beside the bytes, in
/// the order of the layers and their planes.
/// </summary>
public static class Messages
{
    public const ushort Version = 1;

    public const int MaxLayers = 16;
    public const int MaxPlanes = 4;
    public const int MaxDescriptors = MaxLayers * MaxPlanes;

    private const int HeaderSize = 4;
    private const int PictureSize = 16;
    private const int LayerSize = 60;
    private const int PlaneSize = 8;
    public const int MaxSize = HeaderSize + PictureSize + MaxLayers * (LayerSize + MaxPlanes * PlaneSize);

    private const int MaxSide = 32768;

    public static byte[] Request(RequestKind kind) => Header((ushort)kind);

    /// <summary>Null when the other side speaks another version.</summary>
    public static RequestKind? ReadRequest(ReadOnlySpan<byte> message)
    {
        var reader = new Reader(message);
        ushort version = reader.U16();
        var kind = (RequestKind)reader.U16();
        if (version != Version) return null;
        return kind is RequestKind.Check or RequestKind.Picture
            ? kind
            : throw new InvalidDataException("unknown request");
    }

    /// <summary>An answer without a picture.</summary>
    public static byte[] Reply(ReplyStatus status) => Header((ushort)status);

    public static (byte[] Message, int[] Descriptors) Reply(Picture picture)
    {
        if (picture.Layers.Count is 0 or > MaxLayers) throw new InvalidDataException("unusable number of layers");
        var message = new byte[MaxSize];
        var writer = new Writer(message);
        writer.U16(Version);
        writer.U16((ushort)ReplyStatus.Ok);
        writer.U32((uint)picture.Width);
        writer.U32((uint)picture.Height);
        writer.U32(picture.RenderNode);
        writer.U32((uint)picture.Layers.Count);
        var descriptors = new List<int>();
        foreach (var layer in picture.Layers)
        {
            writer.U32(layer.BufferWidth);
            writer.U32(layer.BufferHeight);
            writer.U32(layer.Format);
            writer.U32((uint)layer.Modifier);
            writer.U32((uint)(layer.Modifier >> 32));
            writer.U32(layer.Source.X);
            writer.U32(layer.Source.Y);
            writer.U32(layer.Source.Width);
            writer.U32(layer.Source.Height);
            writer.U32((uint)layer.Target.X);
            writer.U32((uint)layer.Target.Y);
            writer.U32((uint)layer.Target.Width);
            writer.U32((uint)layer.Target.Height);
            writer.U16(layer.Alpha);
            writer.U16((ushort)layer.Blend);
            writer.U32((uint)layer.Planes.Count);
            foreach (var plane in layer.Planes)
            {
                writer.U32(plane.Offset);
                writer.U32(plane.Pitch);
                descriptors.Add(plane.Descriptor);
            }
        }
        return (message[..writer.Position], [.. descriptors]);
    }

    /// <summary>
    /// Reads an answer. The picture takes over the descriptors; they stay the caller's when this throws
    /// or returns no picture.
    /// </summary>
    public static (ReplyStatus Status, Picture? Picture) ReadReply(ReadOnlySpan<byte> message, IReadOnlyList<int> descriptors)
    {
        var reader = new Reader(message);
        ushort version = reader.U16();
        var status = (ReplyStatus)reader.U16();
        if (version != Version) return (ReplyStatus.OtherVersion, null);
        if (status != ReplyStatus.Ok || reader.AtEnd) return (status, null);

        int width = Side(reader.U32()), height = Side(reader.U32());
        uint renderNode = reader.U32();
        uint count = reader.U32();
        if (count is 0 or > MaxLayers) throw new InvalidDataException("unusable number of layers");
        var layers = new Layer[count];
        int next = 0;
        for (int i = 0; i < count; i++)
        {
            uint bufferWidth = (uint)Side(reader.U32()), bufferHeight = (uint)Side(reader.U32());
            uint format = reader.U32();
            ulong modifier = reader.U32() | (ulong)reader.U32() << 32;
            var source = new SourceArea(reader.U32(), reader.U32(), reader.U32(), reader.U32());
            var target = new TargetArea((int)reader.U32(), (int)reader.U32(), (int)reader.U32(), (int)reader.U32());
            ushort alpha = reader.U16();
            var blend = (LayerBlend)reader.U16();
            uint planeCount = reader.U32();
            if (planeCount is 0 or > MaxPlanes || next + planeCount > descriptors.Count)
                throw new InvalidDataException("unusable number of buffer planes");
            var planes = new BufferPlane[planeCount];
            for (int p = 0; p < planeCount; p++)
                planes[p] = new BufferPlane(descriptors[next++], reader.U32(), reader.U32());
            layers[i] = new Layer(bufferWidth, bufferHeight, format, modifier, source, target, alpha, blend, planes);
        }
        if (!reader.AtEnd || next != descriptors.Count) throw new InvalidDataException("unexpected data after the layers");
        return (status, new Picture(width, height, renderNode, layers));
    }

    private static int Side(uint value) =>
        value is > 0 and <= MaxSide ? (int)value : throw new InvalidDataException("unusable picture size");

    private static byte[] Header(ushort value)
    {
        var message = new byte[HeaderSize];
        var writer = new Writer(message);
        writer.U16(Version);
        writer.U16(value);
        return message;
    }

    private ref struct Writer(Span<byte> target)
    {
        private readonly Span<byte> _target = target;
        public int Position { get; private set; }

        public void U16(ushort value)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(_target[Position..], value);
            Position += 2;
        }

        public void U32(uint value)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(_target[Position..], value);
            Position += 4;
        }
    }

    private ref struct Reader(ReadOnlySpan<byte> source)
    {
        private ReadOnlySpan<byte> _rest = source;
        public readonly bool AtEnd => _rest.IsEmpty;

        public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

        private ReadOnlySpan<byte> Take(int count)
        {
            if (_rest.Length < count) throw new InvalidDataException("the message is too short");
            var taken = _rest[..count];
            _rest = _rest[count..];
            return taken;
        }
    }
}
