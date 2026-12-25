using System.Runtime.InteropServices;

namespace ScreenHelper;

/// <summary>The parts of libdrm that only read. Struct layouts are the library's own.</summary>
internal static unsafe class DrmNative
{
    public const int OpenReadWrite = 2, OpenCloseOnExec = 0x80000;
    public const uint BufferHasModifier = 2;
    public const nuint ReleaseHandle = 0x40086409; // DRM_IOCTL_GEM_CLOSE
    public const int NameLength = 32;

    private const string Drm = "libdrm.so.2";

    [DllImport("libc", SetLastError = true)]
    public static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc")] public static extern int close(int fd);

    [DllImport(Drm)] public static extern int drmDropMaster(int fd);
    [DllImport(Drm)] public static extern int drmIsMaster(int fd);
    [DllImport(Drm)] public static extern int drmSetClientCap(int fd, ulong capability, ulong value);
    [DllImport(Drm)] public static extern int drmIoctl(int fd, nuint request, void* argument);
    [DllImport(Drm)] public static extern Resources* drmModeGetResources(int fd);
    [DllImport(Drm)] public static extern void drmModeFreeResources(Resources* resources);
    [DllImport(Drm)] public static extern Output* drmModeGetCrtc(int fd, uint id);
    [DllImport(Drm)] public static extern void drmModeFreeCrtc(Output* output);
    /// <summary>Answers from what the kernel knows already, without asking the monitor.</summary>
    [DllImport(Drm)] public static extern Connector* drmModeGetConnectorCurrent(int fd, uint id);
    [DllImport(Drm)] public static extern void drmModeFreeConnector(Connector* connector);
    [DllImport(Drm)] public static extern PlaneList* drmModeGetPlaneResources(int fd);
    [DllImport(Drm)] public static extern void drmModeFreePlaneResources(PlaneList* planes);
    [DllImport(Drm)] public static extern ObjectProperties* drmModeObjectGetProperties(int fd, uint id, uint type);
    [DllImport(Drm)] public static extern void drmModeFreeObjectProperties(ObjectProperties* properties);
    [DllImport(Drm)] public static extern PropertyInfo* drmModeGetProperty(int fd, uint id);
    [DllImport(Drm)] public static extern void drmModeFreeProperty(PropertyInfo* property);
    [DllImport(Drm, SetLastError = true)] public static extern FrameBuffer* drmModeGetFB2(int fd, uint id);
    [DllImport(Drm)] public static extern void drmModeFreeFB2(FrameBuffer* buffer);
    [DllImport(Drm, SetLastError = true)]
    public static extern int drmPrimeHandleToFD(int fd, uint handle, uint flags, out int descriptor);

    [StructLayout(LayoutKind.Sequential)]
    public struct Resources
    {
        public int BufferCount;
        public uint* Buffers;
        public int OutputCount;
        public uint* Outputs;
        public int ConnectorCount;
        public uint* Connectors;
        // The rest is not used.
    }

    /// <summary>drmModeConnector.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Connector
    {
        public uint Id, EncoderId, Type, TypeNumber;
        // The rest is not used.
    }

    /// <summary>drmModeCrtc.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Output
    {
        public uint Id, BufferId, X, Y, Width, Height;
        public int HasMode;
        // The rest is not used.
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PlaneList
    {
        public uint Count;
        public uint* Planes;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ObjectProperties
    {
        public uint Count;
        public uint* Ids;
        public ulong* Values;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PropertyInfo
    {
        public uint Id, Flags;
        public fixed byte Name[NameLength];
        public int ValueCount;
        public ulong* Values;
        public int ValueNameCount;
        public ValueName* ValueNames;
        // The rest is not used.
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ValueName
    {
        public ulong Value;
        public fixed byte Name[NameLength];
    }

    /// <summary>drmModeFB2.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct FrameBuffer
    {
        public uint Id, Width, Height, Format;
        public ulong Modifier;
        public uint Flags;
        public fixed uint Handles[4];
        public fixed uint Pitches[4];
        public fixed uint Offsets[4];
    }
}
