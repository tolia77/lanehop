using System;

namespace Desktop.Platform.Linux;

internal enum LinuxSessionKind
{
    NoDisplay,
    X11,
    Wayland,
}

/// <summary>Works out which kind of graphical session the app runs in, from its environment.</summary>
internal static class LinuxSession
{
    public static LinuxSessionKind Detect(Func<string, string?> getEnvironmentVariable)
    {
        bool IsSet(string name) => !string.IsNullOrWhiteSpace(getEnvironmentVariable(name));

        var type = getEnvironmentVariable("XDG_SESSION_TYPE")?.Trim();
        if (string.Equals(type, "wayland", StringComparison.OrdinalIgnoreCase))
            return LinuxSessionKind.Wayland;

        // Any other type than x11 (missing, "tty", "unspecified") says nothing about the display, so
        // the display variables decide. Wayland goes first: its desktops set DISPLAY too, and an X11
        // client there opens fine but captures black pictures.
        if (!string.Equals(type, "x11", StringComparison.OrdinalIgnoreCase) && IsSet("WAYLAND_DISPLAY"))
            return LinuxSessionKind.Wayland;

        return IsSet("DISPLAY") ? LinuxSessionKind.X11 : LinuxSessionKind.NoDisplay;
    }
}
