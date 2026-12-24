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

        var session = isLinux
            ? LinuxSession.Detect(getEnvironmentVariable).X11Status()
            : CapabilityStatus.Unavailable(UnavailableReason.UnsupportedSession);
        if (session.IsAvailable) return new X11Clipboard(log);
#pragma warning restore CA1416

        log.Warning($"clipboard: {session}");
        return new UnavailableClipboard(session.Reason);
    }
}
