using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Interfaces;
using Desktop.Services.Video;

namespace Desktop.Platform.Windows;

/// <summary>
/// Windows screen capture using GDI BitBlt with a DIB section for direct pixel access.
/// Captures the primary monitor as BGRA pixel data.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsScreenCaptureService : IScreenCaptureService
{
    private readonly LogService _log;
    private readonly RetryThrottle _reopen = new();
    private readonly object _sync = new();
    private Surface? _surface;
    private bool _losing;
    private bool _disposed;

    public WindowsScreenCaptureService(LogService log)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));

        var monitor = WindowsPrimaryMonitor.Read()
            ?? throw new InvalidOperationException("Failed to find the primary monitor");
        _surface = OpenSurface(monitor.Handle, monitor.Area);
    }

    private Surface OpenSurface(IntPtr handle, MonitorArea monitor)
    {
        var surface = new Surface(handle, monitor.Width, monitor.Height);
        _log.Info($"WindowsScreenCapture: display {monitor.Width}x{monitor.Height}");
        return surface;
    }

    public ScreenCaptureResult Capture(ScreenFrame? recycled = null)
    {
        lock (_sync)
        {
            if (_disposed) return ScreenCaptureResult.Lost;

            ScreenFrame? frame = null;
            string reason = "";
            try
            {
                frame = TryCapture(recycled, out reason);
            }
            catch (InvalidOperationException ex)
            {
                reason = ex.Message;
            }

            // Once per loss: this runs for every frame.
            bool lost = frame is null;
            if (lost != _losing)
            {
                _losing = lost;
                if (lost) _log.Warning($"WindowsScreenCapture: capture failed ({reason}), retrying");
                else _log.Info("WindowsScreenCapture: capture works again");
            }
            return frame is null ? ScreenCaptureResult.Lost : ScreenCaptureResult.New(frame);
        }
    }

    private ScreenFrame? TryCapture(ScreenFrame? recycled, out string reason)
    {
        reason = "no primary monitor";
        if (WindowsPrimaryMonitor.Read() is not var (handle, monitor)) return null;

        // Another monitor of the same size needs a new screen device context too.
        if (_surface is { } current
            && (current.Monitor, current.Width, current.Height) != (handle, monitor.Width, monitor.Height))
        {
            CloseSurface();
            _surface = OpenSurface(handle, monitor);
        }
        else if (_surface is null)
        {
            reason = "waiting to reopen";
            if (!_reopen.TryBegin()) return null;
            _surface = OpenSurface(handle, monitor);
        }

        // The screen's device context starts at the primary monitor's corner.
        if (!BitBlt(_surface.MemDc, 0, 0, monitor.Width, monitor.Height, _surface.ScreenDc, 0, 0, SRCCOPY))
        {
            reason = "BitBlt failed";
            CloseSurface();
            return null;
        }

        var frame = ScreenFrame.Reuse(recycled, monitor.Width, monitor.Height, monitor.Width * 4);
        Marshal.Copy(_surface.Bits, frame.Pixels, 0, frame.Pixels.Length);
        return frame;
    }

    private void CloseSurface()
    {
        _surface?.Dispose();
        _surface = null;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            CloseSurface();
        }
    }

    /// <summary>Screen device context and the bitmap it is copied into, for one monitor and size.</summary>
    private sealed class Surface : IDisposable
    {
        private readonly IntPtr _bitmap;
        private readonly IntPtr _oldBitmap;

        public IntPtr Monitor { get; }
        public int Width { get; }
        public int Height { get; }
        public IntPtr ScreenDc { get; }
        public IntPtr MemDc { get; }
        public IntPtr Bits { get; }

        public Surface(IntPtr monitor, int width, int height)
        {
            Monitor = monitor;
            Width = width;
            Height = height;

            ScreenDc = GetDC(IntPtr.Zero);
            if (ScreenDc == IntPtr.Zero)
                throw new InvalidOperationException("Failed to get screen device context");

            MemDc = CreateCompatibleDC(ScreenDc);
            if (MemDc == IntPtr.Zero)
            {
                ReleaseDC(IntPtr.Zero, ScreenDc);
                throw new InvalidOperationException("Failed to create compatible DC");
            }

            var bmi = new BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>();
            bmi.bmiHeader.biWidth = width;
            bmi.bmiHeader.biHeight = -height; // negative = top-down DIB (matches expected scanline order)
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = BI_RGB;

            _bitmap = CreateDIBSection(MemDc, ref bmi, DIB_RGB_COLORS, out var bits, IntPtr.Zero, 0);
            if (_bitmap == IntPtr.Zero)
            {
                DeleteDC(MemDc);
                ReleaseDC(IntPtr.Zero, ScreenDc);
                throw new InvalidOperationException("Failed to create DIB section for screen capture");
            }
            Bits = bits;
            _oldBitmap = SelectObject(MemDc, _bitmap);
        }

        public void Dispose()
        {
            SelectObject(MemDc, _oldBitmap);
            DeleteObject(_bitmap);
            DeleteDC(MemDc);
            ReleaseDC(IntPtr.Zero, ScreenDc);
        }
    }

    // --- Constants ---

    private const uint SRCCOPY = 0x00CC0020;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;

    // --- Structs ---

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
    }

    // --- P/Invoke ---

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc, ref BITMAPINFO pbmi, uint usage,
        out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(
        IntPtr hdc, int x, int y, int cx, int cy,
        IntPtr hdcSrc, int x1, int y1, uint rop);
}
