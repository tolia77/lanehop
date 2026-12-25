using System;
using Desktop.Platform.Linux;
using Desktop.Services;
using Desktop.Services.Clipboard;
using Desktop.Services.Clipboard.Platforms;

namespace Desktop.Platform;

/// <summary>Chooses the clipboard class for each operating system and session.</summary>
internal static class ClipboardCatalog
{
    public static ISystemClipboard ForCurrentSystem(LogService log) =>
        For(OperatingSystem.IsWindows(), OperatingSystem.IsLinux(), Environment.GetEnvironmentVariable, log);

    internal static ISystemClipboard For(
        bool isWindows, bool isLinux, Func<string, string?> getEnvironmentVariable, LogService log)
    {
        // Constructing a clipboard calls nothing system-specific, only starting it does.
#pragma warning disable CA1416
        if (isWindows) return new WindowsClipboard(log);

        var session = CapabilityStatus.Unavailable(UnavailableReason.UnsupportedSession);
        if (isLinux)
        {
            var kind = LinuxSession.Detect(getEnvironmentVariable);
            // Whether the desktop has the interface shows only once it is asked.
            if (kind == LinuxSessionKind.Wayland)
                return new WaylandClipboard(log, WaylandConnection.FindSocket(getEnvironmentVariable));
            session = kind.X11Status();
        }
        if (session.IsAvailable) return new X11Clipboard(log);
#pragma warning restore CA1416

        log.Warning($"clipboard: {session}");
        return new UnavailableClipboard(session.Reason);
    }
}
