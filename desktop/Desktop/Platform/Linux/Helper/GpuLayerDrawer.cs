using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Desktop.Services.Video;
using HelperProtocol;
using static Desktop.Platform.Linux.Helper.GpuNative;

namespace Desktop.Platform.Linux.Helper;

/// <summary>
/// Draws the layers over each other with OpenGL ES and reads the result back. Needs no window and
/// no display server, only the render node, which every logged-in user may open.
/// </summary>
internal sealed unsafe class GpuLayerDrawer : ILayerDrawer
{
    private readonly int _device = -1;
    private readonly nint _allocator;
    private readonly nint _display;
    private readonly nint _context;
    private readonly uint _program;
    private readonly int _alphaUniform, _pixelAlphaUniform, _multiplyUniform;
    private readonly delegate* unmanaged<nint, nint, uint, nint, int*, nint> _createImage;
    private readonly delegate* unmanaged<nint, nint, uint> _destroyImage;
    private readonly delegate* unmanaged<uint, nint, void> _imageToTexture;
    private uint _target, _frameBuffer;
    private int _width, _height;
    private bool _disposed;

    public GpuLayerDrawer(uint renderNode)
    {
        try
        {
            string path = $"/dev/dri/renderD{renderNode}";
            _device = open(path, OpenReadWrite | OpenCloseOnExec);
            if (_device < 0)
                throw new IOException($"cannot open {path}: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError())}");
            _allocator = gbm_create_device(_device);
            if (_allocator == 0) throw new InvalidOperationException("the graphics driver does not support buffers");
            _display = eglGetPlatformDisplay(PlatformGbm, _allocator, 0);
            if (_display == 0 || eglInitialize(_display, out _, out _) == 0) throw EglFailure("starting EGL");
            _context = CreateContext();
            try
            {
                _createImage = (delegate* unmanaged<nint, nint, uint, nint, int*, nint>)Function("eglCreateImageKHR");
                _destroyImage = (delegate* unmanaged<nint, nint, uint>)Function("eglDestroyImageKHR");
                _imageToTexture = (delegate* unmanaged<uint, nint, void>)Function("glEGLImageTargetTexture2DOES");
                _program = BuildProgram();
                _alphaUniform = glGetUniformLocation(_program, "alpha");
                _pixelAlphaUniform = glGetUniformLocation(_program, "pixelAlpha");
                _multiplyUniform = glGetUniformLocation(_program, "multiply");
            }
            finally
            {
                ReleaseContext();
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public ScreenFrame Draw(Picture picture, ScreenFrame? recycled)
    {
        // Captures run on changing threads, and a context belongs to one thread at a time.
        MakeCurrent(_context);
        try
        {
            PrepareTarget(picture.Width, picture.Height);
            glViewport(0, 0, _width, _height);
            glClearColor(0, 0, 0, 1);
            glClear(ColorBufferBit);
            glEnable(Blend);
            glBlendFunc(One, OneMinusSrcAlpha);
            glUseProgram(_program);
            foreach (var layer in picture.Layers) DrawLayer(layer);

            var frame = ScreenFrame.Reuse(recycled, _width, _height, _width * 4);
            fixed (byte* pixels = frame.Pixels)
                glReadPixels(0, 0, _width, _height, Rgba, UnsignedByte, pixels);
            uint error = glGetError();
            if (error == 0) return frame;
            while (glGetError() is not (0 or ContextLost)) { }
            throw new InvalidOperationException($"OpenGL error 0x{error:X}");
        }
        finally
        {
            ReleaseContext();
        }
    }

    private void DrawLayer(Layer layer)
    {
        nint image = Import(layer);
        uint texture = 0;
        try
        {
            glGenTextures(1, out texture);
            glBindTexture(TextureExternal, texture);
            bool scaled = layer.Source.Width != (uint)layer.Target.Width << 16
                || layer.Source.Height != (uint)layer.Target.Height << 16;
            glTexParameteri(TextureExternal, MinFilter, scaled ? Linear : Nearest);
            glTexParameteri(TextureExternal, MagFilter, scaled ? Linear : Nearest);
            _imageToTexture(TextureExternal, image);

            glUniform1f(_alphaUniform, layer.Alpha / (float)ushort.MaxValue);
            glUniform1f(_pixelAlphaUniform, layer.Blend == LayerBlend.Opaque ? 0 : 1);
            glUniform1f(_multiplyUniform, layer.Blend == LayerBlend.Coverage ? 1 : 0);

            // Upwards in OpenGL is downwards here: the first row read back is the top one.
            var (s, t) = (layer.Source, layer.Target);
            float left = 2f * t.X / _width - 1, right = 2f * ((float)t.X + t.Width) / _width - 1;
            float top = 2f * t.Y / _height - 1, bottom = 2f * ((float)t.Y + t.Height) / _height - 1;
            float sourceWidth = layer.BufferWidth * 65536f, sourceHeight = layer.BufferHeight * 65536f;
            float u0 = s.X / sourceWidth, u1 = ((float)s.X + s.Width) / sourceWidth;
            float v0 = s.Y / sourceHeight, v1 = ((float)s.Y + s.Height) / sourceHeight;
            float* corners = stackalloc float[]
            {
                left, top, u0, v0,
                right, top, u1, v0,
                left, bottom, u0, v1,
                right, bottom, u1, v1,
            };
            glEnableVertexAttribArray(PositionAttribute);
            glEnableVertexAttribArray(SourceAttribute);
            glVertexAttribPointer(PositionAttribute, 2, Float, 0, 4 * sizeof(float), corners);
            glVertexAttribPointer(SourceAttribute, 2, Float, 0, 4 * sizeof(float), corners + 2);
            glDrawArrays(TriangleStrip, 0, 4);
        }
        finally
        {
            if (texture != 0) glDeleteTextures(1, ref texture);
            _destroyImage(_display, image);
        }
    }

    private nint Import(Layer layer)
    {
        var a = new List<int>
        {
            ImageWidth, (int)layer.BufferWidth, ImageHeight, (int)layer.BufferHeight, ImageFormat, (int)layer.Format,
        };
        for (int i = 0; i < layer.Planes.Count; i++)
        {
            var plane = layer.Planes[i];
            int first = i < 3 ? FirstPlane + i * 3 : FourthPlane;
            a.AddRange([first, plane.Descriptor, first + 1, (int)plane.Offset, first + 2, (int)plane.Pitch]);
            if (layer.Modifier == Layer.NoModifier) continue;
            int modifier = FirstPlaneModifier + i * 2;
            a.AddRange([modifier, (int)(uint)layer.Modifier, modifier + 1, (int)(uint)(layer.Modifier >> 32)]);
        }
        a.Add(EglNone);
        fixed (int* attributes = a.ToArray())
        {
            nint image = _createImage(_display, 0, LinuxBuffer, 0, attributes);
            return image != 0
                ? image
                : throw EglFailure($"importing a buffer (format 0x{layer.Format:X}, modifier 0x{layer.Modifier:X})");
        }
    }

    private void PrepareTarget(int width, int height)
    {
        if (_frameBuffer != 0 && (width, height) == (_width, _height))
        {
            glBindFramebuffer(FrameBuffer, _frameBuffer);
            return;
        }
        if (_frameBuffer != 0) glDeleteFramebuffers(1, ref _frameBuffer);
        if (_target != 0) glDeleteTextures(1, ref _target);
        glGenTextures(1, out _target);
        glBindTexture(Texture2D, _target);
        glTexImage2D(Texture2D, 0, (int)Rgba, width, height, 0, Rgba, UnsignedByte, 0);
        glGenFramebuffers(1, out _frameBuffer);
        glBindFramebuffer(FrameBuffer, _frameBuffer);
        glFramebufferTexture2D(FrameBuffer, ColorAttachment, Texture2D, _target, 0);
        uint status = glCheckFramebufferStatus(FrameBuffer);
        if (status != FrameBufferComplete)
            throw new InvalidOperationException($"cannot draw at {width}x{height}: 0x{status:X}");
        (_width, _height) = (width, height);
    }

    private nint CreateContext()
    {
        eglBindAPI(OpenGlEs);
        nint context = eglCreateContext(_display, 0, 0, [ContextVersion, 2, EglNone]);
        if (context == 0) throw EglFailure("creating a context");
        MakeCurrent(context);
        return context;
    }

    private void MakeCurrent(nint context)
    {
        eglBindAPI(OpenGlEs); // also a setting of the thread
        if (eglMakeCurrent(_display, 0, 0, context) == 0) throw EglFailure("using the context");
    }

    private void ReleaseContext() => eglMakeCurrent(_display, 0, 0, 0);

    private static nint Function(string name) =>
        eglGetProcAddress(name) is var address and not 0
            ? address
            : throw new InvalidOperationException($"the graphics driver has no {name}");

    private static uint BuildProgram()
    {
        uint program = glCreateProgram();
        Attach(program, VertexShader, """
            attribute vec2 position;
            attribute vec2 source;
            varying vec2 at;
            void main() { at = source; gl_Position = vec4(position, 0.0, 1.0); }
            """);
        // Red and blue change places, because frames start with blue.
        Attach(program, FragmentShader, """
            #extension GL_OES_EGL_image_external : require
            precision highp float;
            varying vec2 at;
            uniform samplerExternalOES picture;
            uniform float alpha;
            uniform float pixelAlpha;
            uniform float multiply;
            void main() {
                vec4 color = texture2D(picture, at);
                float cover = mix(1.0, color.a, pixelAlpha);
                gl_FragColor = vec4(color.bgr * mix(1.0, color.a, multiply), cover) * alpha;
            }
            """);
        glBindAttribLocation(program, PositionAttribute, "position");
        glBindAttribLocation(program, SourceAttribute, "source");
        glLinkProgram(program);
        glGetProgramiv(program, LinkStatus, out int linked);
        return linked != 0 ? program : throw new InvalidOperationException("the graphics driver refused the shaders");
    }

    private static void Attach(uint program, uint type, string source)
    {
        uint shader = glCreateShader(type);
        glShaderSource(shader, 1, [source], 0);
        glCompileShader(shader);
        glAttachShader(program, shader);
        glDeleteShader(shader); // goes with the program
    }

    private static InvalidOperationException EglFailure(string what) =>
        new($"{what} failed: EGL error 0x{eglGetError():X}");

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Ending the display would leave the context alive if it were current somewhere; it never is.
        if (_context != 0) eglDestroyContext(_display, _context);
        if (_display != 0) eglTerminate(_display);
        if (_allocator != 0) gbm_device_destroy(_allocator);
        if (_device >= 0) close(_device);
    }
}
