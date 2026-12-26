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
    private readonly string? _desktopSocketPath;
    private readonly Func<IX11Keyboard?> _connectX11;
    private readonly Func<string?> _findInputMethods;

    /// <remarks>The paths and the functions are a test seam; production passes only the session.</remarks>
    public HelperDisplayBackendProvider(
        LinuxSessionKind session, string? socketPath = null, Func<uint, ILayerDrawer>? openDrawer = null,
        FindMonitor? findMonitor = null, string? desktopSocketPath = null,
        Func<IX11Keyboard?>? connectX11 = null, Func<string?>? findInputMethods = null)
    {
        _session = session;
        _socketPath = socketPath ?? HelperPaths.Socket;
        _openDrawer = openDrawer ?? (node => new GpuLayerDrawer(node));
        _findMonitor = findMonitor;
        _desktopSocketPath = desktopSocketPath ?? WaylandConnection.FindSocket(Environment.GetEnvironmentVariable);
        _connectX11 = connectX11 ?? X11Keyboard.Connect;
        _findInputMethods = findInputMethods ?? InputMethodTypist.FindAddress;
    }

    public string Name => "helper";

    public CapabilityStatus CheckSession() => _session.HelperStatus();

    public IDisplayBackend Open(LogService log) => Open(log, new InputGate());

    /// <param name="gate">Stops a text that is being typed when input must no longer go to the helper.</param>
    public IDisplayBackend Open(LogService log, InputGate gate) => new HelperDisplayBackend(
        Name,
        new HelperScreen(new HelperClient(_socketPath), _openDrawer, log),
        new HelperClient(_socketPath),
        _findMonitor ?? new DesktopMonitors(log).Find,
        CreateTypist(),
        gate,
        helperSeen: File.Exists(_socketPath),
        log);

    /// <summary>Typing goes to the desktop, so it works without the helper as well.</summary>
    public DesktopTypist CreateTypist() =>
        new(_desktopSocketPath, new X11SpareKeys(_connectX11), new InputMethodTypist(_findInputMethods));
}
