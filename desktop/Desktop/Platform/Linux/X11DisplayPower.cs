using System;
using System.Runtime.Versioning;
using Desktop.Native;
using Desktop.Services;
using Desktop.Services.Display;

namespace Desktop.Platform.Linux;

/// <summary>Asks the X server whether it put the monitor to sleep (DPMS).</summary>
[SupportedOSPlatform("linux")]
internal sealed class X11DisplayPower : IDisplayPower
{
    private readonly object _sync = new();
    private readonly IntPtr _display;
    private readonly bool _supported;
    private bool _disposed;

    public X11DisplayPower(LogService log)
    {
        X11Interop.XInitThreads();
        _display = X11Interop.XOpenDisplay(null);
        if (_display == IntPtr.Zero)
            throw new DisplayUnavailableException(
                UnavailableReason.NoDisplay, "Failed to open X11 display for the monitor's power state.");

        X11ErrorGuard.Watch(_display);
        _supported = X11Interop.DPMSQueryExtension(_display, out _, out _) != 0
            && X11Interop.DPMSCapable(_display) != 0;
        if (!_supported)
            log.Warning("X11DisplayPower: the X server does not manage monitor power, sleep is not noticed");
    }

    public bool IsAsleep
    {
        get
        {
            lock (_sync)
            {
                if (_disposed || !_supported) return false;
                X11ErrorGuard.Install();
                return X11Interop.DPMSInfo(_display, out ushort level, out _) != 0
                    && level != X11Interop.DPMSModeOn;
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            X11ErrorGuard.Unwatch(_display);
            X11Interop.XCloseDisplay(_display);
        }
    }
}
