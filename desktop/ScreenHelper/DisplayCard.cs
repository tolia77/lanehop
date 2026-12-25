using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using HelperProtocol;
using static ScreenHelper.DrmNative;

namespace ScreenHelper;

/// <summary>One graphics card, opened only to look at what it shows.</summary>
internal sealed unsafe class DisplayCard : IDisposable
{
    private const uint OutputObject = 0xCCCCCCCC, PlaneObject = 0xEEEEEEEE, ConnectorObject = 0xC0C0C0C0;
    private const ulong AllPlanes = 2, AtomicProperties = 3, VirtualCursor = 6;
    private const int Attempts = 3;

    /// <summary>A property's name, and the names of its values if it has any. They never change.</summary>
    private sealed record Property(string Name, IReadOnlyDictionary<ulong, string> Values);

    private readonly string _path;
    private readonly uint _renderNode;
    private readonly Dictionary<uint, Property> _properties = [];
    private int _fd;

    private DisplayCard(string path, int fd)
    {
        _path = path;
        _fd = fd;
        _renderNode = FindRenderNode(path);
    }

    /// <summary>Null when the card cannot show anything or cannot be opened safely.</summary>
    public static DisplayCard? TryOpen(string path)
    {
        int fd = open(path, OpenReadWrite | OpenCloseOnExec);
        if (fd < 0) return null;
        try
        {
            // The first to open a card controls it, and the desktop environment could not start then.
            if (drmDropMaster(fd) == 0 || drmIsMaster(fd) == 0)
            {
                if (drmSetClientCap(fd, AllPlanes, 1) == 0 && drmSetClientCap(fd, AtomicProperties, 1) == 0)
                {
                    // Virtual machines hide the cursor otherwise. Older kernels do not know this one.
                    drmSetClientCap(fd, VirtualCursor, 1);
                    var card = new DisplayCard(path, fd);
                    fd = -1;
                    return card;
                }
            }
            return null;
        }
        finally
        {
            if (fd >= 0) close(fd);
        }
    }

    /// <summary>The device was unplugged.</summary>
    public bool IsGone => !File.Exists(_path);

    /// <summary>Null when the card shows nothing. Throws <see cref="IOException"/> when a buffer cannot be taken.</summary>
    /// <param name="monitorCount">Passed on with the picture.</param>
    public Picture? Read(int monitorCount)
    {
        for (int attempt = 1; ; attempt++)
        {
            if (LayerSelection.Choose(Outputs(), Planes()) is not { } chosen) return null;
            try
            {
                return Export(chosen.Output, chosen.Planes, monitorCount);
            }
            catch (IOException) when (attempt < Attempts)
            {
                // The next picture can replace a buffer between finding and taking it.
            }
        }
    }

    public void Dispose()
    {
        if (_fd >= 0) close(_fd);
        _fd = -1;
    }

    private Picture Export(OutputState output, IReadOnlyList<PlaneState> planes, int monitorCount)
    {
        if (planes.Count > Messages.MaxLayers) throw new IOException($"{planes.Count} layers are too many");
        var layers = new List<Layer>();
        var picture = new Picture(
            output.Width, output.Height, _renderNode, MonitorName(output.Id), monitorCount, layers);
        try
        {
            foreach (var plane in planes) layers.Add(Export(plane));
            return picture;
        }
        catch
        {
            picture.Dispose();
            throw;
        }
    }

    /// <summary>The connector that an output feeds, or empty when there is none.</summary>
    private string MonitorName(uint outputId)
    {
        Resources* resources = drmModeGetResources(_fd);
        if (resources == null) return "";
        try
        {
            for (int i = 0; i < resources->ConnectorCount; i++)
            {
                uint id = resources->Connectors[i];
                if (Properties(id, ConnectorObject).GetValueOrDefault("CRTC_ID").Value != outputId) continue;
                Connector* connector = drmModeGetConnectorCurrent(_fd, id);
                if (connector == null) continue;
                string name = Monitors.Name(connector->Type, connector->TypeNumber);
                drmModeFreeConnector(connector);
                return name;
            }
            return "";
        }
        finally
        {
            drmModeFreeResources(resources);
        }
    }

    private Layer Export(PlaneState plane)
    {
        FrameBuffer* buffer = drmModeGetFB2(_fd, plane.BufferId);
        if (buffer == null) throw Failure("reading a buffer");
        var planes = new List<BufferPlane>();
        try
        {
            for (int i = 0; i < Messages.MaxPlanes && buffer->Handles[i] != 0; i++)
            {
                if (drmPrimeHandleToFD(_fd, buffer->Handles[i], OpenCloseOnExec, out int descriptor) != 0)
                    throw Failure("exporting a buffer");
                planes.Add(new BufferPlane(descriptor, buffer->Offsets[i], buffer->Pitches[i]));
            }
            if (planes.Count == 0) throw new IOException("the kernel hides the buffer");
            return new Layer(
                buffer->Width, buffer->Height, buffer->Format,
                (buffer->Flags & BufferHasModifier) != 0 ? buffer->Modifier : Layer.NoModifier,
                plane.Source, plane.Target, plane.Alpha, plane.Blend, planes);
        }
        catch
        {
            foreach (var taken in planes) HelperSocket.CloseDescriptor(taken.Descriptor);
            throw;
        }
        finally
        {
            for (int i = 0; i < Messages.MaxPlanes; i++) Release(buffer, i);
            drmModeFreeFB2(buffer);
        }
    }

    /// <summary>Planes of one buffer often share a handle, which can be released only once.</summary>
    private void Release(FrameBuffer* buffer, int index)
    {
        uint handle = buffer->Handles[index];
        if (handle == 0) return;
        for (int i = 0; i < index; i++)
            if (buffer->Handles[i] == handle) return;
        ulong request = handle; // struct drm_gem_close: the handle and padding
        drmIoctl(_fd, ReleaseHandle, &request);
    }

    private List<OutputState> Outputs()
    {
        var result = new List<OutputState>();
        Resources* resources = drmModeGetResources(_fd);
        if (resources == null) return result;
        for (int i = 0; i < resources->OutputCount; i++)
        {
            uint id = resources->Outputs[i];
            Output* output = drmModeGetCrtc(_fd, id);
            if (output == null) continue;
            bool active = output->HasMode != 0 && Properties(id, OutputObject).GetValueOrDefault("ACTIVE").Value != 0;
            result.Add(new OutputState(id, active, (int)output->Width, (int)output->Height));
            drmModeFreeCrtc(output);
        }
        drmModeFreeResources(resources);
        return result;
    }

    private List<PlaneState> Planes()
    {
        var result = new List<PlaneState>();
        PlaneList* list = drmModeGetPlaneResources(_fd);
        if (list == null) return result;
        for (int i = 0; i < list->Count; i++)
        {
            var p = Properties(list->Planes[i], PlaneObject);
            uint Number(string name) => (uint)p.GetValueOrDefault(name).Value;
            if (Number("FB_ID") == 0 || Number("CRTC_ID") == 0) continue;
            result.Add(new PlaneState(
                list->Planes[i],
                (PlaneType)Number("type"),
                Number("CRTC_ID"),
                Number("FB_ID"),
                new SourceArea(Number("SRC_X"), Number("SRC_Y"), Number("SRC_W"), Number("SRC_H")),
                new TargetArea((int)Number("CRTC_X"), (int)Number("CRTC_Y"), (int)Number("CRTC_W"), (int)Number("CRTC_H")),
                p.TryGetValue("alpha", out var alpha) ? (ushort)Math.Min(alpha.Value, ushort.MaxValue) : ushort.MaxValue,
                p.GetValueOrDefault("pixel blend mode").Name switch
                {
                    "None" => LayerBlend.Opaque,
                    "Coverage" => LayerBlend.Coverage,
                    _ => LayerBlend.Premultiplied,
                },
                p.TryGetValue("zpos", out var height) ? height.Value : null));
        }
        drmModeFreePlaneResources(list);
        return result;
    }

    /// <summary>Current values by property name, each with the value's own name if it has one.</summary>
    private Dictionary<string, (ulong Value, string? Name)> Properties(uint id, uint type)
    {
        var result = new Dictionary<string, (ulong, string?)>();
        ObjectProperties* list = drmModeObjectGetProperties(_fd, id, type);
        if (list == null) return result;
        for (int i = 0; i < list->Count; i++)
        {
            if (!_properties.TryGetValue(list->Ids[i], out var property))
            {
                if (Describe(list->Ids[i]) is not { } described) continue;
                _properties[list->Ids[i]] = property = described;
            }
            ulong value = list->Values[i];
            result[property.Name] = (value, property.Values.GetValueOrDefault(value));
        }
        drmModeFreeObjectProperties(list);
        return result;
    }

    private Property? Describe(uint id)
    {
        PropertyInfo* info = drmModeGetProperty(_fd, id);
        if (info == null) return null;
        var values = new Dictionary<ulong, string>();
        for (int i = 0; i < info->ValueNameCount; i++)
            values[info->ValueNames[i].Value] = Text(info->ValueNames[i].Name);
        var property = new Property(Text(info->Name), values);
        drmModeFreeProperty(info);
        return property;
    }

    private static string Text(byte* name)
    {
        var bytes = new ReadOnlySpan<byte>(name, NameLength);
        int end = bytes.IndexOf((byte)0);
        return Encoding.ASCII.GetString(end < 0 ? bytes : bytes[..end]);
    }

    private static uint FindRenderNode(string path)
    {
        const string prefix = "renderD";
        string siblings = $"/sys/class/drm/{Path.GetFileName(path)}/device/drm";
        string? node = Directory.Exists(siblings)
            ? Directory.GetDirectories(siblings, prefix + "*").Select(Path.GetFileName).FirstOrDefault()
            : null;
        // Without one the app finds no such device and says that the card cannot be used.
        return node != null && uint.TryParse(node.AsSpan(prefix.Length), CultureInfo.InvariantCulture, out uint number)
            ? number
            : 0;
    }

    private static IOException Failure(string what) =>
        new($"{what} failed: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError())}");
}
