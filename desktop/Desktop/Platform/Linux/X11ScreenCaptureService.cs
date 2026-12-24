using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Desktop.Native;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Interfaces;
using Desktop.Services.Video;

namespace Desktop.Platform.Linux;

/// <summary>Captures the primary monitor of an X11 session, through shared memory where possible.</summary>
[SupportedOSPlatform("linux")]
internal sealed class X11ScreenCaptureService : IScreenCaptureService
{
    private const int BitsPerPixel = 32;

    private readonly LogService _log;
    private readonly IntPtr _display;
    private readonly int _screen;
    private readonly IntPtr _rootWindow;
    private readonly X11PrimaryMonitor _primaryMonitor;
    private readonly object _sync = new();

    // The shared-memory image fits one size only. Zero while there is none for _imageSize, which
    // then stays on the slow path until the size changes.
    private IntPtr _shmImage;
    private int _shmStride;
    private (int Width, int Height) _imageSize;
    // XShmCreateImage keeps a pointer to this struct and XShmGetImage reads it on every frame, so
    // it must never move: a compacting GC would leave the pointer dangling (BadShmSeg).
    private readonly X11Interop.XShmSegmentInfo[] _shmInfoPinned =
        GC.AllocateArray<X11Interop.XShmSegmentInfo>(1, pinned: true);
    private ref X11Interop.XShmSegmentInfo _shmInfo => ref _shmInfoPinned[0];
    private bool _losing;
    private bool _disposed;

    public X11ScreenCaptureService(LogService log)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));

        X11Interop.XInitThreads();
        _display = X11Interop.XOpenDisplay(null);
        if (_display == IntPtr.Zero)
            throw new DisplayUnavailableException(
                UnavailableReason.NoDisplay,
                "Failed to open X11 display for screen capture. Ensure DISPLAY is set.");

        X11ErrorGuard.Watch(_display);
        _screen = X11Interop.XDefaultScreen(_display);
        _rootWindow = X11Interop.XRootWindow(_display, _screen);
        _primaryMonitor = new X11PrimaryMonitor(log, _display, _rootWindow);
        // Remembers a monitor that is there now, in case it is removed before the first capture.
        _primaryMonitor.ReadForCapture();
    }

    public ScreenCaptureResult Capture(ScreenFrame? recycled = null)
    {
        lock (_sync)
        {
            if (_disposed) return ScreenCaptureResult.Lost;

            // The size can change again between reading it and the capture; that attempt then fails
            // and the next one uses the new size.
            var frame = _primaryMonitor.ReadForCapture() is { } monitor ? CaptureMonitor(monitor, recycled) : null;

            // Once per loss: this runs for every frame.
            bool lost = frame is null;
            if (lost != _losing)
            {
                _losing = lost;
                if (lost) _log.Warning($"X11ScreenCapture: capture failed (X11 error {X11ErrorGuard.TakeError(_display)}), retrying");
                else _log.Info("X11ScreenCapture: capture works again");
            }
            return frame is null ? ScreenCaptureResult.Lost : ScreenCaptureResult.New(frame);
        }
    }

    private ScreenFrame? CaptureMonitor(MonitorArea monitor, ScreenFrame? recycled)
    {
        if (_imageSize != (monitor.Width, monitor.Height))
        {
            CloseShm();
            _imageSize = (monitor.Width, monitor.Height);
            _log.Info($"X11ScreenCapture: monitor {monitor.Width}x{monitor.Height} at {monitor.X},{monitor.Y}");
            OpenShm(monitor.Width, monitor.Height);
        }

        return CaptureShmFrame(monitor, recycled) ?? CaptureSlowFrame(monitor, recycled);
    }

    private void OpenShm(int width, int height)
    {
        if (X11Interop.XShmQueryExtension(_display) == 0)
        {
            _log.Warning("X11ScreenCapture: XShm not available, using XGetImage fallback");
            return;
        }

        var visual = X11Interop.XDefaultVisual(_display, _screen);
        var depth = (uint)X11Interop.XDefaultDepth(_display, _screen);

        _shmInfo = new X11Interop.XShmSegmentInfo();
        var image = X11Interop.XShmCreateImage(
            _display, visual, depth,
            X11Interop.ZPixmap, IntPtr.Zero,
            ref _shmInfo, (uint)width, (uint)height);

        if (image == IntPtr.Zero)
        {
            _log.Warning("X11ScreenCapture: XShmCreateImage failed, using fallback");
            return;
        }

        var ximg = Marshal.PtrToStructure<X11Interop.XImage>(image);
        if (ximg.bits_per_pixel != BitsPerPixel)
        {
            X11Interop.XDestroyImage(image);
            return;
        }

        _shmInfo.shmid = X11Interop.shmget(
            X11Interop.IPC_PRIVATE, (nint)ximg.bytes_per_line * ximg.height,
            X11Interop.IPC_CREAT | X11Interop.SHM_R | X11Interop.SHM_W);

        if (_shmInfo.shmid < 0)
        {
            _log.Warning("X11ScreenCapture: shmget failed, using fallback");
            X11Interop.XDestroyImage(image);
            return;
        }

        _shmInfo.shmaddr = X11Interop.shmat(_shmInfo.shmid, IntPtr.Zero, 0);
        if (_shmInfo.shmaddr == IntPtr.Zero || _shmInfo.shmaddr == new IntPtr(-1))
        {
            _log.Warning("X11ScreenCapture: shmat failed, using fallback");
            X11Interop.shmctl(_shmInfo.shmid, X11Interop.IPC_RMID, IntPtr.Zero);
            X11Interop.XDestroyImage(image);
            return;
        }

        _shmInfo.readOnly = 0;

        Marshal.WriteIntPtr(image,
            Marshal.OffsetOf<X11Interop.XImage>(nameof(X11Interop.XImage.data)).ToInt32(),
            _shmInfo.shmaddr);

        // A refusal arrives as a protocol error, at the latest during XSync.
        X11ErrorGuard.TakeError(_display);
        bool attached = X11Interop.XShmAttach(_display, ref _shmInfo) != 0;
        // Both sides are attached once the server has processed the request, so mark the segment
        // for removal now: the kernel frees it when the last side detaches, even after a crash.
        X11Interop.XSync(_display, false);
        X11Interop.shmctl(_shmInfo.shmid, X11Interop.IPC_RMID, IntPtr.Zero);

        if (!attached || X11ErrorGuard.TakeError(_display) != 0)
        {
            _log.Warning("X11ScreenCapture: XShmAttach failed, using fallback");
            X11Interop.shmdt(_shmInfo.shmaddr);
            X11Interop.XDestroyImage(image);
            return;
        }

        _shmImage = image;
        _shmStride = ximg.bytes_per_line;
        _log.Info("X11ScreenCapture: XShm initialized successfully");
    }

    private void CloseShm()
    {
        if (_shmImage == IntPtr.Zero) return;
        X11Interop.XShmDetach(_display, ref _shmInfo);
        X11Interop.XSync(_display, false);
        X11Interop.shmdt(_shmInfo.shmaddr);
        X11Interop.XDestroyImage(_shmImage);
        _shmImage = IntPtr.Zero;
    }

    private ScreenFrame? CaptureShmFrame(MonitorArea monitor, ScreenFrame? recycled)
    {
        if (_shmImage == IntPtr.Zero) return null;
        if (X11Interop.XShmGetImage(
                _display, _rootWindow, _shmImage,
                monitor.X, monitor.Y, X11Interop.AllPlanes) == 0)
            return null;

        return CopyFrame(_shmInfo.shmaddr, monitor, _shmStride, recycled);
    }

    private ScreenFrame? CaptureSlowFrame(MonitorArea monitor, ScreenFrame? recycled)
    {
        var image = X11Interop.XGetImage(
            _display, _rootWindow,
            monitor.X, monitor.Y, (uint)monitor.Width, (uint)monitor.Height,
            X11Interop.AllPlanes, X11Interop.ZPixmap);

        if (image == IntPtr.Zero) return null;

        try
        {
            var ximg = Marshal.PtrToStructure<X11Interop.XImage>(image);
            return ximg.bits_per_pixel == BitsPerPixel
                ? CopyFrame(ximg.data, monitor, ximg.bytes_per_line, recycled)
                : null;
        }
        finally
        {
            X11Interop.XDestroyImage(image);
        }
    }

    private static ScreenFrame CopyFrame(IntPtr pixels, MonitorArea monitor, int stride, ScreenFrame? recycled)
    {
        var frame = ScreenFrame.Reuse(recycled, monitor.Width, monitor.Height, stride);
        Marshal.Copy(pixels, frame.Pixels, 0, frame.Pixels.Length);
        return frame;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;

            CloseShm();
            X11ErrorGuard.Unwatch(_display);
            X11Interop.XCloseDisplay(_display);
        }
    }
}
