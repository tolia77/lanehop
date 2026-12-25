using System;
using System.Collections.Generic;
using Desktop.Platform.Linux;
using Desktop.Platform.Linux.Helper;
using Desktop.Platform.Windows;
using Desktop.Services.Display;

namespace Desktop.Platform;

/// <summary>Lists each operating system's display backends in order of preference.</summary>
internal static class DisplayBackendCatalog
{
    public static IReadOnlyList<IDisplayBackendProvider> ForCurrentSystem() =>
        For(OperatingSystem.IsWindows(), OperatingSystem.IsLinux(), Environment.GetEnvironmentVariable);

    internal static IReadOnlyList<IDisplayBackendProvider> For(
        bool isWindows, bool isLinux, Func<string, string?> getEnvironmentVariable)
    {
        if (isWindows) return [new WindowsDisplayBackendProvider()];
        if (isLinux)
        {
            var session = LinuxSession.Detect(getEnvironmentVariable);
            return [new X11DisplayBackendProvider(session), new HelperDisplayBackendProvider(session)];
        }
        return [];
    }
}
