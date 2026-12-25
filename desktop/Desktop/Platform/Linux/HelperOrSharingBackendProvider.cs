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

    public IDisplayBackend Open(LogService log) => new HelperOrSharingBackend(
        _helper.Open(log),
        new SharingDisplay(
            new DesktopPortal(DesktopPortal.WheelStepFor(Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP"))),
            new SharingPermissionStore(SharingPermissionStore.DefaultPath(), log),
            _helper.CreateTypist(),
            log),
        log);
}
