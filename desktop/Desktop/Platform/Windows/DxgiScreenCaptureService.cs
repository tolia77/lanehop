using System;
using System.Runtime.Versioning;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Interfaces;
using Desktop.Services.Video;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using static Vortice.Direct3D11.D3D11;
using static Vortice.DXGI.DXGI;

namespace Desktop.Platform.Windows;

/// <summary>
/// Windows screen capture via DXGI Desktop Duplication.
///
/// The legacy <see cref="WindowsScreenCaptureService"/> uses GDI BitBlt, which forces a
/// full GPU→CPU readback every frame (~29ms on real hardware, even at ~5% CPU — it blocks
/// on DWM, not compute). Desktop Duplication acquires the already-composited desktop
/// surface on the GPU and only copies a CPU-readable staging texture, which is typically
/// several times faster on real hardware.
///
/// NOTE: Desktop Duplication is unavailable on most headless/VM display adapters
/// (DuplicateOutput throws). Construction failure is expected there — the DI factory
/// falls back to GDI. This class never weakens the existing path; it is purely additive.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class DxgiScreenCaptureService : IScreenCaptureService
{
    private const uint AcquireTimeoutMs = 15;

    private readonly LogService _log;
    private readonly RetryThrottle _reopen = new();
    private readonly object _sync = new();
    private Duplication? _duplication;
    private bool _losing;
    private bool _disposed;

    public DxgiScreenCaptureService(LogService log)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));

        var monitor = WindowsPrimaryMonitor.Read()
            ?? throw new InvalidOperationException("DXGI: no primary monitor");
        _duplication = Open(monitor.Handle, monitor.Area);
    }

    private Duplication Open(IntPtr monitor, MonitorArea area)
    {
        var duplication = new Duplication(monitor, area);
        _log.Info($"DxgiScreenCapture: display {area.Width}x{area.Height}, rotation {duplication.Rotation} (Desktop Duplication)");
        return duplication;
    }

    public ScreenCaptureResult Capture(ScreenFrame? recycled = null)
    {
        lock (_sync)
        {
            if (_disposed) return ScreenCaptureResult.Lost;

            ScreenCaptureResult result;
            string reason;
            try
            {
                result = TryCapture(recycled, out reason);
            }
            catch (Exception ex)
            {
                // Display changes, locked screens and driver resets all end up here. Nothing of
                // the old duplication can be trusted afterwards.
                result = ScreenCaptureResult.Lost;
                reason = ex.Message;
                Close();
            }

            // Once per loss: this runs for every frame.
            bool lost = result.Outcome == ScreenCaptureOutcome.Lost;
            if (lost != _losing)
            {
                _losing = lost;
                if (lost) _log.Warning($"DxgiScreenCapture: capture failed ({reason}), retrying");
                else _log.Info("DxgiScreenCapture: capture works again");
            }
            return result;
        }
    }

    private ScreenCaptureResult TryCapture(ScreenFrame? recycled, out string reason)
    {
        reason = "no primary monitor";
        if (WindowsPrimaryMonitor.Read() is not { } monitor)
        {
            Close();
            return ScreenCaptureResult.Lost;
        }

        if (_duplication is { } current && (current.Monitor != monitor.Handle || current.Area != monitor.Area))
            Close();

        if (_duplication is null)
        {
            reason = "waiting to reopen";
            if (!_reopen.TryBegin()) return ScreenCaptureResult.Lost;
            _duplication = Open(monitor.Handle, monitor.Area);
        }

        reason = "no picture yet";
        return _duplication.Capture(recycled);
    }

    private void Close()
    {
        var duplication = _duplication;
        _duplication = null;
        try { duplication?.Dispose(); }
        catch (Exception ex) { _log.Warning($"DxgiScreenCapture: closing failed: {ex.Message}"); }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            Close();
        }
    }

    /// <summary>
    /// Everything tied to one monitor in one mode. The factory, adapter and device belong here too:
    /// a factory keeps describing the monitors as they were when it was created, and the primary
    /// monitor can move to another graphics card.
    /// </summary>
    private sealed class Duplication : IDisposable
    {
        private readonly ID3D11Device _device;
        private readonly ID3D11DeviceContext _context;
        private readonly IDXGIOutputDuplication _output;
        private ID3D11Texture2D? _staging;
        private bool _hasPicture;

        public IntPtr Monitor { get; }
        public MonitorArea Area { get; }
        public FrameRotation Rotation { get; }

        public Duplication(IntPtr monitor, MonitorArea area)
        {
            Monitor = monitor;
            Area = area;

            using var factory = CreateDXGIFactory1<IDXGIFactory1>();
            var (adapter, output) = FindOutput(factory, monitor);
            using (adapter)
            using (output)
            using (var output1 = output.QueryInterface<IDXGIOutput1>())
            {
                FeatureLevel[] levels = { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 };
                // With an explicit adapter the driver type has to be Unknown.
                Result res = D3D11CreateDevice(
                    adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport, levels,
                    out ID3D11Device? device, out ID3D11DeviceContext? context);
                if (res.Failure || device is null || context is null)
                {
                    context?.Dispose();
                    device?.Dispose();
                    throw new InvalidOperationException($"DXGI: D3D11CreateDevice failed ({res})");
                }

                _device = device;
                _context = context;
                try
                {
                    _output = output1.DuplicateOutput(device);
                    Rotation = _output.Description.Rotation switch
                    {
                        ModeRotation.Rotate90 => FrameRotation.Clockwise90,
                        ModeRotation.Rotate180 => FrameRotation.Clockwise180,
                        ModeRotation.Rotate270 => FrameRotation.Clockwise270,
                        _ => FrameRotation.None,
                    };
                }
                catch
                {
                    _output?.Dispose();
                    context.Dispose();
                    device.Dispose();
                    throw;
                }
            }
        }

        private static (IDXGIAdapter1 Adapter, IDXGIOutput Output) FindOutput(IDXGIFactory1 factory, IntPtr monitor)
        {
            for (uint a = 0; factory.EnumAdapters1(a, out IDXGIAdapter1? adapter).Success && adapter is not null; a++)
            {
                for (uint o = 0; adapter.EnumOutputs(o, out IDXGIOutput? output).Success && output is not null; o++)
                {
                    if (output.Description.Monitor == monitor) return (adapter, output);
                    output.Dispose();
                }
                adapter.Dispose();
            }
            throw new InvalidOperationException("DXGI: no graphics card shows the primary monitor");
        }

        public ScreenCaptureResult Capture(ScreenFrame? recycled)
        {
            Result acquired = _output.AcquireNextFrame(AcquireTimeoutMs, out _, out IDXGIResource? resource);
            using (resource)
            {
                // No screen change within the timeout.
                if (acquired == Vortice.DXGI.ResultCode.WaitTimeout)
                    return _hasPicture ? ScreenCaptureResult.Unchanged : ScreenCaptureResult.Lost;
                if (acquired.Failure || resource is null)
                    throw new InvalidOperationException($"DXGI: AcquireNextFrame failed ({acquired})");

                try
                {
                    using var texture = resource.QueryInterface<ID3D11Texture2D>();
                    PrepareStaging(texture.Description);
                    _context.CopyResource(_staging!, texture);
                }
                finally
                {
                    _output.ReleaseFrame();
                }
            }

            var frame = ReadStaging(recycled);
            _hasPicture = true;
            return ScreenCaptureResult.New(frame);
        }

        private void PrepareStaging(Texture2DDescription source)
        {
            if (_staging is { } staging
                && staging.Description.Width == source.Width && staging.Description.Height == source.Height)
                return;

            _staging?.Dispose();
            _staging = null;
            _staging = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = source.Width,
                Height = source.Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
                MiscFlags = ResourceOptionFlags.None,
            });
        }

        /// <summary>The duplicated texture is laid out as the panel is built, so a turned monitor needs turning here.</summary>
        private ScreenFrame ReadStaging(ScreenFrame? recycled)
        {
            var staging = _staging!;
            int width = (int)staging.Description.Width;
            int height = (int)staging.Description.Height;
            var (frameWidth, frameHeight) = FrameRotator.SizeAfter(Rotation, width, height);
            var frame = ScreenFrame.Reuse(recycled, frameWidth, frameHeight, frameWidth * 4);

            MappedSubresource map = _context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                FrameRotator.Copy(map.DataPointer, (int)map.RowPitch, width, height, Rotation, frame);
            }
            finally
            {
                _context.Unmap(staging, 0);
            }
            return frame;
        }

        public void Dispose()
        {
            _staging?.Dispose();
            _output.Dispose();
            _context.Dispose();
            _device.Dispose();
        }
    }
}
