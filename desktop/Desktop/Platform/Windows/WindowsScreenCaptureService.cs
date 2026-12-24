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
/// <remarks>
/// Captures run on changing threads, but a device context belongs to the thread that got it: only
/// that thread may release it, and it can become invalid when the thread ends. So every capture gets
/// its own, and only the bitmap is kept.
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class WindowsScreenCaptureService : IScreenCaptureService
{
    private readonly LogService _log;
    private readonly object _sync = new();
    private Picture? _picture;
    private bool _losing;
    private bool _disposed;

    public WindowsScreenCaptureService(LogService log)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));

        var monitor = WindowsPrimaryMonitor.Read()
            ?? throw new InvalidOperationException("Failed to find the primary monitor");
        _picture = OpenPicture(monitor.Area);
    }

    private Picture OpenPicture(MonitorArea monitor)
    {
        var picture = new Picture(monitor.Width, monitor.Height);
        _log.Info($"WindowsScreenCapture: display {monitor.Width}x{monitor.Height}");
        return picture;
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
        if (WindowsPrimaryMonitor.Read() is not var (_, monitor)) return null;

        if (_picture is { } old && (old.Width, old.Height) != (monitor.Width, monitor.Height)) ClosePicture();
        _picture ??= OpenPicture(monitor);

        if (!_picture.CopyScreen())
        {
            reason = "copying the screen failed";
            return null;
        }

        var frame = ScreenFrame.Reuse(recycled, monitor.Width, monitor.Height, monitor.Width * 4);
        Marshal.Copy(_picture.Bits, frame.Pixels, 0, frame.Pixels.Length);
        return frame;
    }

    private void ClosePicture()
    {
        _picture?.Dispose();
        _picture = null;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            ClosePicture();
        }
    }

    /// <summary>Bitmap the screen is copied into, for one size.</summary>
    private sealed class Picture : IDisposable
    {
        private readonly IntPtr _bitmap;

        public int Width { get; }
        public int Height { get; }
        public IntPtr Bits { get; }

        public Picture(int width, int height)
        {
            Width = width;
            Height = height;

            var bmi = new BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>();
            bmi.bmiHeader.biWidth = width;
            bmi.bmiHeader.biHeight = -height; // negative = top-down DIB (matches expected scanline order)
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = BI_RGB;

            _bitmap = CreateDIBSection(IntPtr.Zero, ref bmi, DIB_RGB_COLORS, out var bits, IntPtr.Zero, 0);
            if (_bitmap == IntPtr.Zero)
                throw new InvalidOperationException("Failed to create DIB section for screen capture");
            Bits = bits;
        }

        /// <summary>Copies the primary monitor: the screen's device context starts at its corner.</summary>
        public bool CopyScreen()
        {
            var screen = GetDC(IntPtr.Zero);
            if (screen == IntPtr.Zero) return false;
            var memory = CreateCompatibleDC(screen);
            try
            {
                if (memory == IntPtr.Zero) return false;
                var previous = SelectObject(memory, _bitmap);
                if (previous == IntPtr.Zero) return false; // the copy would miss the bitmap
                bool copied = BitBlt(memory, 0, 0, Width, Height, screen, 0, 0, SRCCOPY);
                SelectObject(memory, previous);
                GdiFlush(); // the bits are read directly afterwards
                return copied;
            }
            finally
            {
                if (memory != IntPtr.Zero) DeleteDC(memory);
                ReleaseDC(IntPtr.Zero, screen);
            }
        }

        public void Dispose() => DeleteObject(_bitmap);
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
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GdiFlush();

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
