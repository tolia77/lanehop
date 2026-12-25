using System;
using System.IO;
using Desktop.Services;
using Desktop.Services.Display;
using HelperProtocol;

namespace Desktop.Platform.Linux.Helper;

/// <summary>Screen and input through the root helper, for sessions where the app cannot reach them by itself.</summary>
internal sealed class HelperDisplayBackendProvider : IDisplayBackendProvider
{
    private readonly LinuxSessionKind _session;
    private readonly string _socketPath;
    private readonly Func<uint, ILayerDrawer> _openDrawer;
    private readonly FindMonitor? _findMonitor;

    /// <remarks>The path and the functions are a test seam; production passes only the session.</remarks>
    public HelperDisplayBackendProvider(
        LinuxSessionKind session, string? socketPath = null, Func<uint, ILayerDrawer>? openDrawer = null,
        FindMonitor? findMonitor = null)
    {
        _session = session;
        _socketPath = socketPath ?? HelperPaths.Socket;
        _openDrawer = openDrawer ?? (node => new GpuLayerDrawer(node));
        _findMonitor = findMonitor;
    }

    public string Name => "helper";

    public CapabilityStatus CheckSession() => _session.HelperStatus();

    public IDisplayBackend Open(LogService log) => new HelperDisplayBackend(
        Name,
        new HelperScreen(new HelperClient(_socketPath), _openDrawer, log),
        new HelperClient(_socketPath),
        _findMonitor ?? new DesktopMonitors(log).Find,
        helperSeen: File.Exists(_socketPath),
        log);
}
