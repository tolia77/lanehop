namespace ScreenHelper;

/// <summary>What the kernel tells about monitors apart from their picture.</summary>
internal static class Monitors
{
    /// <summary>By the kernel's number of the connector type.</summary>
    private static readonly string[] Types =
    [
        "Unknown", "VGA", "DVI-I", "DVI-D", "DVI-A", "Composite", "SVIDEO", "LVDS", "Component", "DIN", "DP",
        "HDMI-A", "HDMI-B", "TV", "eDP", "Virtual", "DSI", "DPI", "Writeback", "SPI", "USB",
    ];

    /// <summary>The name that desktops use as well, such as "eDP-1".</summary>
    public static string Name(uint type, uint number) =>
        $"{(type < Types.Length ? Types[type] : Types[0])}-{number}";

    /// <summary>
    /// How many monitors belong to the desktop, blanked ones too. Read from the kernel's list, because
    /// that covers cards that are not open here.
    /// </summary>
    public static int Count(string connectors = "/sys/class/drm")
    {
        if (!Directory.Exists(connectors)) return 0;
        return Directory.GetDirectories(connectors, "card*-*").Count(IsEnabled);
    }

    private static bool IsEnabled(string connector)
    {
        try
        {
            return File.ReadAllText(Path.Combine(connector, "enabled")).Trim() == "enabled";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // unplugged just now
        }
    }
}
