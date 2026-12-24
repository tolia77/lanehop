using System.Runtime.InteropServices;
using static Native;

/// <summary>One GPU buffer as dma-buf fds, in whatever tiled layout the driver chose.</summary>
internal sealed record DmaFrame(int Width, int Height, uint Format, ulong Modifier, int[] Fds, uint[] Pitches, uint[] Offsets);

/// <summary>Copies a tiled GPU buffer into plain RGBA by drawing it with OpenGL ES on the render node.</summary>
internal sealed unsafe class GpuReader
{
    private const uint Texture2D = 0x0DE1, TextureExternal = 0x8D65, Framebuffer = 0x8D40, Rgba = 0x1908, UByte = 0x1401;

    private readonly nint _display;
    private readonly nint _gbm;
    private readonly uint _program;
    private readonly delegate* unmanaged<nint, nint, uint, nint, int*, nint> _createImage;
    private readonly delegate* unmanaged<nint, nint, uint> _destroyImage;
    private readonly delegate* unmanaged<uint, nint, void> _imageToTexture;

    public GpuReader(string renderNode)
    {
        int fd = open(renderNode, O_RDWR | O_CLOEXEC);
        if (fd < 0) throw new InvalidOperationException($"cannot open {renderNode}, errno {Marshal.GetLastPInvokeError()}");
        _gbm = gbm_create_device(fd);
        _display = eglGetPlatformDisplay(0x31D7, _gbm, 0);
        if (eglInitialize(_display, out _, out _) == 0) throw Egl("eglInitialize");
        eglBindAPI(0x30A0);
        nint context = eglCreateContext(_display, 0, 0, [0x3098, 2, 0x3038]);
        if (context == 0 || eglMakeCurrent(_display, 0, 0, context) == 0) throw Egl("context");

        _createImage = (delegate* unmanaged<nint, nint, uint, nint, int*, nint>)eglGetProcAddress("eglCreateImageKHR");
        _destroyImage = (delegate* unmanaged<nint, nint, uint>)eglGetProcAddress("eglDestroyImageKHR");
        _imageToTexture = (delegate* unmanaged<uint, nint, void>)eglGetProcAddress("glEGLImageTargetTexture2DOES");
        _program = BuildProgram();
        Console.WriteLine($"gpu: {Marshal.PtrToStringUTF8(glGetString(0x1F01))}");
    }

    public byte[] Read(DmaFrame f)
    {
        nint image = Import(f);
        glGenTextures(1, out uint source);
        glBindTexture(TextureExternal, source);
        glTexParameteri(TextureExternal, 0x2801, 0x2600);
        glTexParameteri(TextureExternal, 0x2800, 0x2600);
        _imageToTexture(TextureExternal, image);

        glGenTextures(1, out uint target);
        glBindTexture(Texture2D, target);
        glTexImage2D(Texture2D, 0, (int)Rgba, f.Width, f.Height, 0, Rgba, UByte, 0);
        glGenFramebuffers(1, out uint fbo);
        glBindFramebuffer(Framebuffer, fbo);
        glFramebufferTexture2D(Framebuffer, 0x8CE0, Texture2D, target, 0);
        RequireFramebuffer();

        glViewport(0, 0, f.Width, f.Height);
        glUseProgram(_program);
        glBindTexture(TextureExternal, source);
        float* quad = stackalloc float[] { -1, -1, 1, -1, -1, 1, 1, 1 };
        uint pos = (uint)glGetAttribLocation(_program, "pos");
        glEnableVertexAttribArray(pos);
        glVertexAttribPointer(pos, 2, 0x1406, 0, 0, quad);
        glDrawArrays(5, 0, 4);

        var pixels = new byte[f.Width * f.Height * 4];
        glReadPixels(0, 0, f.Width, f.Height, Rgba, UByte, pixels);
        uint error = glGetError();

        glDeleteFramebuffers(1, ref fbo);
        glDeleteTextures(1, ref target);
        glDeleteTextures(1, ref source);
        _destroyImage(_display, image);
        if (error != 0) throw new InvalidOperationException($"OpenGL error 0x{error:X}");
        return pixels;
    }

    /// <summary>Paints four known colours into a driver-tiled buffer, reads it back, and checks them.</summary>
    public bool SelfTest()
    {
        const int w = 1920, h = 1080;
        nint bo = gbm_bo_create(_gbm, w, h, 0x34325258, 1 | 4);
        if (bo == 0) throw new InvalidOperationException("gbm_bo_create failed");
        int planes = gbm_bo_get_plane_count(bo);
        var frame = new DmaFrame(w, h, 0x34325258, gbm_bo_get_modifier(bo),
            Enumerable.Range(0, planes).Select(_ => gbm_bo_get_fd(bo)).ToArray(),
            Enumerable.Range(0, planes).Select(i => gbm_bo_get_stride_for_plane(bo, i)).ToArray(),
            Enumerable.Range(0, planes).Select(i => gbm_bo_get_offset(bo, i)).ToArray());
        Console.WriteLine($"self-test buffer: modifier 0x{frame.Modifier:X}, {planes} plane(s)");

        nint image = Import(frame);
        glGenTextures(1, out uint tex);
        glBindTexture(Texture2D, tex);
        _imageToTexture(Texture2D, image);
        glGenFramebuffers(1, out uint fbo);
        glBindFramebuffer(Framebuffer, fbo);
        glFramebufferTexture2D(Framebuffer, 0x8CE0, Texture2D, tex, 0);
        RequireFramebuffer();
        (int X, int Y, byte R, byte G, byte B)[] quads =
            [(0, 0, 255, 0, 0), (w / 2, 0, 0, 255, 0), (0, h / 2, 0, 0, 255), (w / 2, h / 2, 255, 255, 0)];
        glEnable(0x0C11);
        foreach (var q in quads)
        {
            glScissor(q.X, q.Y, w / 2, h / 2);
            glClearColor(q.R / 255f, q.G / 255f, q.B / 255f, 1);
            glClear(0x4000);
        }
        glDisable(0x0C11);
        glFinish();
        glDeleteFramebuffers(1, ref fbo);
        glDeleteTextures(1, ref tex);
        _destroyImage(_display, image);

        byte[] px = Read(frame);
        bool ok = quads.All(q =>
        {
            int i = ((q.Y + h / 4) * w + q.X + w / 4) * 4;
            return px[i] == q.R && px[i + 1] == q.G && px[i + 2] == q.B;
        });
        foreach (int fd in frame.Fds) close(fd);
        gbm_bo_destroy(bo);
        return ok;
    }

    private nint Import(DmaFrame f)
    {
        var a = new List<int> { 0x3057, f.Width, 0x3056, f.Height, 0x3271, (int)f.Format };
        for (int i = 0; i < f.Fds.Length; i++)
        {
            int plane = i < 3 ? 0x3272 + i * 3 : 0x3440;
            a.AddRange([plane, f.Fds[i], plane + 1, (int)f.Offsets[i], plane + 2, (int)f.Pitches[i]]);
            if (f.Modifier != 0x00FFFFFFFFFFFFFF)
                a.AddRange([0x3443 + i * 2, (int)(f.Modifier & 0xFFFFFFFF), 0x3444 + i * 2, (int)(f.Modifier >> 32)]);
        }
        a.Add(0x3038);
        fixed (int* p = a.ToArray())
        {
            nint image = _createImage(_display, 0, 0x3270, 0, p);
            return image != 0 ? image : throw Egl("importing the buffer");
        }
    }

    private static uint BuildProgram()
    {
        uint program = glCreateProgram();
        Attach(0x8B31, "attribute vec2 pos; varying vec2 uv; void main(){ uv = pos*0.5+0.5; gl_Position = vec4(pos,0.0,1.0); }");
        Attach(0x8B30, "#extension GL_OES_EGL_image_external : require\nprecision highp float; varying vec2 uv; uniform samplerExternalOES tex; void main(){ gl_FragColor = vec4(texture2D(tex, uv).rgb, 1.0); }");
        glLinkProgram(program);
        glGetProgramiv(program, 0x8B82, out int linked);
        return linked != 0 ? program : throw new InvalidOperationException("shader did not link");

        void Attach(uint type, string source)
        {
            uint shader = glCreateShader(type);
            glShaderSource(shader, 1, [source], 0);
            glCompileShader(shader);
            glAttachShader(program, shader);
        }
    }

    private static void RequireFramebuffer()
    {
        uint status = glCheckFramebufferStatus(Framebuffer);
        if (status != 0x8CD5) throw new InvalidOperationException($"framebuffer incomplete: 0x{status:X}");
    }

    private static InvalidOperationException Egl(string what) => new($"{what} failed, EGL error 0x{eglGetError():X}");
}
