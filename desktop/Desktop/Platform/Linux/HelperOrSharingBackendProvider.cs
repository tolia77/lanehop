using System;
using Desktop.Platform.Linux.Helper;
using Desktop.Platform.Linux.Sharing;
using Desktop.Services;
using Desktop.Services.Display;

namespace Desktop.Platform.Linux;

/// <summary>For sessions where the app cannot reach screen and input by itself.</summary>
internal sealed class HelperOrSharingBackendProvider(LinuxSessionKind session) : IDisplayBackendProvider
{
    private readonly HelperDisplayBackendProvider _helper = new(session);

    public string Name => "helper or sharing";

    public CapabilityStatus CheckSession() => _helper.CheckSession();

    public IDisplayBackend Open(LogService log)
    {
        string? desktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP");
        var gate = new InputGate();
        return new HelperOrSharingBackend(
            _helper.Open(log, gate),
            new SharingDisplay(
                new DesktopPortal(DesktopPortal.WheelStepFor(desktop), DesktopPortal.PositionsArePixelsOn(desktop)),
                new SharingPermissionStore(SharingPermissionStore.DefaultPath(), log),
                _helper.CreateTypist(),
                log),
            gate,
            log);
    }
}
