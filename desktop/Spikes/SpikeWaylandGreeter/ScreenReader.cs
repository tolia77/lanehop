using System.Runtime.InteropServices;
using System.Text;
using static Native;

internal sealed record Plane(uint Id, string Type, uint FbId, uint CrtcId, int X, int Y);

/// <summary>Finds what the display hardware is showing right now and exports it as a GPU buffer.</summary>
internal sealed unsafe class ScreenReader
{
    private const uint PlaneObject = 0xEEEEEEEE;
    private readonly int _fd;

    public string RenderNode { get; }

    private ScreenReader(int fd, string renderNode)
    {
        _fd = fd;
        RenderNode = renderNode;
    }

    public static ScreenReader Open()
    {
        foreach (string card in Directory.GetFiles("/dev/dri", "card*").Order())
        {
            int fd = open(card, O_RDWR | O_CLOEXEC);
            if (fd < 0) continue;
            drmSetClientCap(fd, 2, 1); // show primary and cursor planes too
            drmSetClientCap(fd, 3, 1); // show atomic properties such as CRTC_X
            string sys = $"/sys/class/drm/{Path.GetFileName(card)}/device/drm";
            string? render = Directory.GetDirectories(sys, "renderD*").FirstOrDefault();
            var reader = new ScreenReader(fd, "/dev/dri/" + Path.GetFileName(render ?? "renderD128"));
            if (reader.Planes().Any(p => p.Type == "primary"))
            {
                Console.WriteLine($"display: {card}, {reader.RenderNode}");
                return reader;
            }
            close(fd);
        }
        throw new InvalidOperationException("no graphics card is showing a picture");
    }

    /// <summary>Planes that are switched on. More than one non-cursor plane means the picture is split up.</summary>
    public List<Plane> Planes()
    {
        var result = new List<Plane>();
        PlaneRes* res = drmModeGetPlaneResources(_fd);
        if (res == null) return result;
        for (int i = 0; i < res->Count; i++)
        {
            uint id = res->Planes[i];
            var p = Properties(id);
            if (p.GetValueOrDefault("FB_ID") == 0 || p.GetValueOrDefault("CRTC_ID") == 0) continue;
            string type = p.GetValueOrDefault("type") switch { 1 => "primary", 2 => "cursor", _ => "overlay" };
            result.Add(new Plane(id, type, (uint)p["FB_ID"], (uint)p["CRTC_ID"],
                (int)p.GetValueOrDefault("CRTC_X"), (int)p.GetValueOrDefault("CRTC_Y")));
        }
        drmModeFreePlaneResources(res);
        return result;
    }

    public DmaFrame Export(uint fbId)
    {
        Fb2* fb = drmModeGetFB2(_fd, fbId);
        if (fb == null) throw new InvalidOperationException($"GETFB2 failed, errno {Marshal.GetLastPInvokeError()}");
        var handles = new List<uint>();
        var fds = new List<int>();
        var pitches = new List<uint>();
        var offsets = new List<uint>();
        try
        {
            for (int i = 0; i < 4 && fb->Handles[i] != 0; i++)
            {
                handles.Add(fb->Handles[i]);
                if (drmPrimeHandleToFD(_fd, fb->Handles[i], O_CLOEXEC, out int dma) != 0)
                    throw new InvalidOperationException($"buffer export failed, errno {Marshal.GetLastPInvokeError()}");
                fds.Add(dma);
                pitches.Add(fb->Pitches[i]);
                offsets.Add(fb->Offsets[i]);
            }
            if (fds.Count == 0) throw new InvalidOperationException("the kernel hid the buffer: this needs root");
            ulong modifier = (fb->Flags & 2) != 0 ? fb->Modifier : 0x00FFFFFFFFFFFFFF;
            return new DmaFrame((int)fb->Width, (int)fb->Height, fb->Format, modifier, [.. fds], [.. pitches], [.. offsets]);
        }
        finally
        {
            foreach (uint h in handles.Distinct()) drmCloseBufferHandle(_fd, h);
            drmModeFreeFB2(fb);
        }
    }

    private Dictionary<string, ulong> Properties(uint planeId)
    {
        var result = new Dictionary<string, ulong>();
        ObjectProps* props = drmModeObjectGetProperties(_fd, planeId, PlaneObject);
        if (props == null) return result;
        for (int i = 0; i < props->Count; i++)
        {
            PropertyHead* p = drmModeGetProperty(_fd, props->Ids[i]);
            if (p == null) continue;
            string name = Encoding.ASCII.GetString(p->Name, 32);
            result[name[..name.IndexOf('\0')]] = props->Values[i];
            drmModeFreeProperty(p);
        }
        drmModeFreeObjectProperties(props);
        return result;
    }
}
