using System.Globalization;
using System.Text.RegularExpressions;

namespace ReControl.Desktop.Platform.Linux.Audio;

/// <summary>One <c>pactl subscribe</c> line: <c>Event '&lt;kind&gt;' on &lt;facility&gt; #&lt;index&gt;</c>.</summary>
internal sealed record PulseEvent(string Kind, string Facility, uint Index);

/// <summary>Parses <c>pactl subscribe</c> lines (R46-07). Pure.</summary>
internal static partial class PulseSubscribeEventParser
{
    [GeneratedRegex(@"^Event '([a-z-]+)' on ([a-z-]+) #(\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex EventLine();

    public static PulseEvent? Parse(string line)
    {
        var m = EventLine().Match(line.TrimEnd('\r'));
        if (!m.Success) return null;
        if (!uint.TryParse(m.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var index)) return null;
        return new PulseEvent(m.Groups[1].Value, m.Groups[2].Value, index);
    }

    /// <summary>
    /// Only <c>change</c>+<c>server</c> (default sink switched) and <c>remove</c>+<c>sink</c>
    /// trigger a default-sink recheck; sink-input churn from every app playing a sound must not.
    /// </summary>
    public static bool TriggersSinkRecheck(PulseEvent e) =>
        (e.Kind == "change" && e.Facility == "server") ||
        (e.Kind == "remove" && e.Facility == "sink");
}
