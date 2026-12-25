using System.Runtime.InteropServices;

namespace Desktop.Platform.Linux.Helper;

/// <summary>The parts of GBM, EGL and OpenGL ES 2 that drawing layers needs.</summary>
internal static unsafe class GpuNative
{
    public const int OpenReadWrite = 2, OpenCloseOnExec = 0x80000;

    [DllImport("libc", SetLastError = true)]
    public static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc")] public static extern int close(int fd);

    private const string Gbm = "libgbm.so.1";
    [DllImport(Gbm)] public static extern nint gbm_create_device(int fd);
    [DllImport(Gbm)] public static extern void gbm_device_destroy(nint device);

    public const uint PlatformGbm = 0x31D7, OpenGlEs = 0x30A0, LinuxBuffer = 0x3270;
    public const int EglNone = 0x3038, ContextVersion = 0x3098;
    public const int ImageHeight = 0x3056, ImageWidth = 0x3057, ImageFormat = 0x3271;
    /// <summary>Descriptor, offset and pitch follow each other, for three planes in a row.</summary>
    public const int FirstPlane = 0x3272, FourthPlane = 0x3440;
    /// <summary>Low and high half follow each other, for four planes in a row.</summary>
    public const int FirstPlaneModifier = 0x3443;

    private const string Egl = "libEGL.so.1";
    [DllImport(Egl)] public static extern nint eglGetPlatformDisplay(uint platform, nint native, nint attributes);
    [DllImport(Egl)] public static extern uint eglInitialize(nint display, out int major, out int minor);
    [DllImport(Egl)] public static extern uint eglTerminate(nint display);
    [DllImport(Egl)] public static extern uint eglBindAPI(uint api);
    [DllImport(Egl)] public static extern nint eglCreateContext(nint display, nint config, nint share, int[] attributes);
    [DllImport(Egl)] public static extern uint eglDestroyContext(nint display, nint context);
    [DllImport(Egl)] public static extern uint eglMakeCurrent(nint display, nint draw, nint read, nint context);
    [DllImport(Egl)] public static extern int eglGetError();
    [DllImport(Egl)] public static extern nint eglGetProcAddress([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    public const uint Texture2D = 0x0DE1, TextureExternal = 0x8D65, MinFilter = 0x2801, MagFilter = 0x2800;
    public const int Nearest = 0x2600, Linear = 0x2601;
    public const uint Rgba = 0x1908, UnsignedByte = 0x1401, Float = 0x1406, TriangleStrip = 5;
    public const uint FrameBuffer = 0x8D40, ColorAttachment = 0x8CE0, FrameBufferComplete = 0x8CD5;
    public const uint ColorBufferBit = 0x4000, Blend = 0x0BE2, One = 1, OneMinusSrcAlpha = 0x0303;
    public const uint VertexShader = 0x8B31, FragmentShader = 0x8B30, LinkStatus = 0x8B82, ContextLost = 0x0507;
    public const uint PositionAttribute = 0, SourceAttribute = 1;

    private const string Gl = "libGLESv2.so.2";
    [DllImport(Gl)] public static extern uint glGetError();
    [DllImport(Gl)] public static extern void glGenTextures(int count, out uint id);
    [DllImport(Gl)] public static extern void glDeleteTextures(int count, ref uint id);
    [DllImport(Gl)] public static extern void glBindTexture(uint target, uint id);
    [DllImport(Gl)] public static extern void glTexParameteri(uint target, uint name, int value);
    [DllImport(Gl)] public static extern void glTexImage2D(
        uint target, int level, int internalFormat, int width, int height, int border, uint format, uint type, nint data);
    [DllImport(Gl)] public static extern void glGenFramebuffers(int count, out uint id);
    [DllImport(Gl)] public static extern void glDeleteFramebuffers(int count, ref uint id);
    [DllImport(Gl)] public static extern void glBindFramebuffer(uint target, uint id);
    [DllImport(Gl)] public static extern void glFramebufferTexture2D(uint target, uint attachment, uint textureTarget, uint texture, int level);
    [DllImport(Gl)] public static extern uint glCheckFramebufferStatus(uint target);
    [DllImport(Gl)] public static extern uint glCreateShader(uint type);
    [DllImport(Gl)] public static extern void glDeleteShader(uint shader);
    [DllImport(Gl)] public static extern void glShaderSource(uint shader, int count, string[] source, nint lengths);
    [DllImport(Gl)] public static extern void glCompileShader(uint shader);
    [DllImport(Gl)] public static extern uint glCreateProgram();
    [DllImport(Gl)] public static extern void glAttachShader(uint program, uint shader);
    [DllImport(Gl)] public static extern void glBindAttribLocation(uint program, uint index, string name);
    [DllImport(Gl)] public static extern void glLinkProgram(uint program);
    [DllImport(Gl)] public static extern void glGetProgramiv(uint program, uint name, out int value);
    [DllImport(Gl)] public static extern void glUseProgram(uint program);
    [DllImport(Gl)] public static extern int glGetUniformLocation(uint program, string name);
    [DllImport(Gl)] public static extern void glUniform1f(int location, float value);
    [DllImport(Gl)] public static extern void glEnableVertexAttribArray(uint index);
    [DllImport(Gl)] public static extern void glVertexAttribPointer(uint index, int size, uint type, byte normalized, int stride, float* data);
    [DllImport(Gl)] public static extern void glDrawArrays(uint mode, int first, int count);
    [DllImport(Gl)] public static extern void glViewport(int x, int y, int width, int height);
    [DllImport(Gl)] public static extern void glEnable(uint capability);
    [DllImport(Gl)] public static extern void glBlendFunc(uint source, uint destination);
    [DllImport(Gl)] public static extern void glClearColor(float red, float green, float blue, float alpha);
    [DllImport(Gl)] public static extern void glClear(uint mask);
    [DllImport(Gl)] public static extern void glReadPixels(int x, int y, int width, int height, uint format, uint type, byte* data);
}
