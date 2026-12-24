using System.Runtime.InteropServices;

internal static unsafe class Native
{
    [DllImport("libc", SetLastError = true)] public static extern int open(string path, int flags);
    [DllImport("libc")] public static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] public static extern int ioctl(int fd, nuint request, nint arg);
    [DllImport("libc", SetLastError = true)] public static extern nint write(int fd, void* data, nint size);
    [DllImport("libc")] public static extern uint geteuid();
    [DllImport("libc", SetLastError = true)] public static extern int chown(string path, uint uid, uint gid);

    public const int O_RDONLY = 0, O_WRONLY = 1, O_RDWR = 2, O_NONBLOCK = 0x800, O_CLOEXEC = 0x80000;

    private const string Drm = "libdrm.so.2";
    [DllImport(Drm)] public static extern int drmSetClientCap(int fd, ulong cap, ulong value);
    [DllImport(Drm)] public static extern PlaneRes* drmModeGetPlaneResources(int fd);
    [DllImport(Drm)] public static extern void drmModeFreePlaneResources(PlaneRes* p);
    [DllImport(Drm)] public static extern ObjectProps* drmModeObjectGetProperties(int fd, uint id, uint type);
    [DllImport(Drm)] public static extern void drmModeFreeObjectProperties(ObjectProps* p);
    [DllImport(Drm)] public static extern PropertyHead* drmModeGetProperty(int fd, uint id);
    [DllImport(Drm)] public static extern void drmModeFreeProperty(PropertyHead* p);
    [DllImport(Drm, SetLastError = true)] public static extern Fb2* drmModeGetFB2(int fd, uint id);
    [DllImport(Drm)] public static extern void drmModeFreeFB2(Fb2* p);
    [DllImport(Drm, SetLastError = true)] public static extern int drmPrimeHandleToFD(int fd, uint handle, uint flags, out int primeFd);
    [DllImport(Drm)] public static extern int drmCloseBufferHandle(int fd, uint handle);

    [StructLayout(LayoutKind.Sequential)] public struct PlaneRes { public uint Count; public uint* Planes; }
    [StructLayout(LayoutKind.Sequential)] public struct ObjectProps { public uint Count; public uint* Ids; public ulong* Values; }
    [StructLayout(LayoutKind.Sequential)] public struct PropertyHead { public uint Id; public uint Flags; public fixed byte Name[32]; }
    [StructLayout(LayoutKind.Sequential)]
    public struct Fb2
    {
        public uint Id, Width, Height, Format;
        public ulong Modifier;
        public uint Flags;
        public fixed uint Handles[4];
        public fixed uint Pitches[4];
        public fixed uint Offsets[4];
    }

    private const string Gbm = "libgbm.so.1";
    [DllImport(Gbm)] public static extern nint gbm_create_device(int fd);
    [DllImport(Gbm)] public static extern nint gbm_bo_create(nint dev, uint w, uint h, uint format, uint flags);
    [DllImport(Gbm)] public static extern void gbm_bo_destroy(nint bo);
    [DllImport(Gbm)] public static extern ulong gbm_bo_get_modifier(nint bo);
    [DllImport(Gbm)] public static extern int gbm_bo_get_plane_count(nint bo);
    [DllImport(Gbm)] public static extern uint gbm_bo_get_stride_for_plane(nint bo, int plane);
    [DllImport(Gbm)] public static extern uint gbm_bo_get_offset(nint bo, int plane);
    [DllImport(Gbm)] public static extern int gbm_bo_get_fd(nint bo);

    private const string Egl = "libEGL.so.1";
    [DllImport(Egl)] public static extern nint eglGetPlatformDisplay(uint platform, nint native, nint attribs);
    [DllImport(Egl)] public static extern uint eglInitialize(nint dpy, out int major, out int minor);
    [DllImport(Egl)] public static extern uint eglBindAPI(uint api);
    [DllImport(Egl)] public static extern nint eglCreateContext(nint dpy, nint config, nint share, int[] attribs);
    [DllImport(Egl)] public static extern uint eglMakeCurrent(nint dpy, nint draw, nint read, nint ctx);
    [DllImport(Egl)] public static extern int eglGetError();
    [DllImport(Egl)] public static extern nint eglGetProcAddress(string name);

    private const string Gl = "libGLESv2.so.2";
    [DllImport(Gl)] public static extern nint glGetString(uint name);
    [DllImport(Gl)] public static extern uint glGetError();
    [DllImport(Gl)] public static extern void glGenTextures(int n, out uint id);
    [DllImport(Gl)] public static extern void glDeleteTextures(int n, ref uint id);
    [DllImport(Gl)] public static extern void glBindTexture(uint target, uint id);
    [DllImport(Gl)] public static extern void glTexParameteri(uint target, uint name, int value);
    [DllImport(Gl)] public static extern void glTexImage2D(uint target, int level, int ifmt, int w, int h, int border, uint fmt, uint type, nint data);
    [DllImport(Gl)] public static extern void glGenFramebuffers(int n, out uint id);
    [DllImport(Gl)] public static extern void glDeleteFramebuffers(int n, ref uint id);
    [DllImport(Gl)] public static extern void glBindFramebuffer(uint target, uint id);
    [DllImport(Gl)] public static extern void glFramebufferTexture2D(uint target, uint att, uint textarget, uint tex, int level);
    [DllImport(Gl)] public static extern uint glCheckFramebufferStatus(uint target);
    [DllImport(Gl)] public static extern uint glCreateShader(uint type);
    [DllImport(Gl)] public static extern void glShaderSource(uint shader, int count, string[] src, nint lengths);
    [DllImport(Gl)] public static extern void glCompileShader(uint shader);
    [DllImport(Gl)] public static extern uint glCreateProgram();
    [DllImport(Gl)] public static extern void glAttachShader(uint program, uint shader);
    [DllImport(Gl)] public static extern void glLinkProgram(uint program);
    [DllImport(Gl)] public static extern void glGetProgramiv(uint program, uint name, out int value);
    [DllImport(Gl)] public static extern void glUseProgram(uint program);
    [DllImport(Gl)] public static extern int glGetAttribLocation(uint program, string name);
    [DllImport(Gl)] public static extern void glEnableVertexAttribArray(uint index);
    [DllImport(Gl)] public static extern void glVertexAttribPointer(uint index, int size, uint type, byte norm, int stride, float* data);
    [DllImport(Gl)] public static extern void glDrawArrays(uint mode, int first, int count);
    [DllImport(Gl)] public static extern void glViewport(int x, int y, int w, int h);
    [DllImport(Gl)] public static extern void glEnable(uint cap);
    [DllImport(Gl)] public static extern void glDisable(uint cap);
    [DllImport(Gl)] public static extern void glScissor(int x, int y, int w, int h);
    [DllImport(Gl)] public static extern void glClearColor(float r, float g, float b, float a);
    [DllImport(Gl)] public static extern void glClear(uint mask);
    [DllImport(Gl)] public static extern void glFinish();
    [DllImport(Gl)] public static extern void glReadPixels(int x, int y, int w, int h, uint fmt, uint type, byte[] data);
}
