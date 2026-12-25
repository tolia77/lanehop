using System;
using System.IO;
using Desktop.Services;
using Desktop.Services.Display;
using HelperProtocol;

namespace Desktop.Platform.Linux.Helper;

/// <summary>The screen through the root helper, for sessions where the app cannot read it by itself.</summary>
internal sealed class HelperDisplayBackendProvider : IDisplayBackendProvider
{
    private readonly LinuxSessionKind _session;
    private readonly string _socketPath;
    private readonly Func<uint, ILayerDrawer> _openDrawer;

    /// <remarks>The path and the factory are a test seam; production passes only the session.</remarks>
    public HelperDisplayBackendProvider(
        LinuxSessionKind session, string? socketPath = null, Func<uint, ILayerDrawer>? openDrawer = null)
    {
        _session = session;
        _socketPath = socketPath ?? HelperPaths.Socket;
        _openDrawer = openDrawer ?? (node => new GpuLayerDrawer(node));
    }

    public string Name => "helper";

    public CapabilityStatus CheckSession() => _session.HelperStatus();

    public IDisplayBackend Open(LogService log) => new HelperDisplayBackend(
        Name,
        new HelperScreen(new HelperClient(_socketPath), _openDrawer, log),
        helperSeen: File.Exists(_socketPath),
        log);
}
