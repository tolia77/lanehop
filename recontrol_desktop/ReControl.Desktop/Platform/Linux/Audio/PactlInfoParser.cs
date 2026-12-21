namespace ReControl.Desktop.Platform.Linux.Audio;

/// <summary>Fields of <c>LC_ALL=C pactl info</c> that Linux capture uses (data-model § PactlInfo).</summary>
/// <param name="ServerName">e.g. <c>pulseaudio</c> or <c>PulseAudio (on PipeWire 1.0.5)</c>; log only.</param>
/// <param name="DefaultSink">Default sink name, or null when the server has none.</param>
internal sealed record PactlInfo(string ServerName, string? DefaultSink);

/// <summary>Parses <c>pactl info</c> output. Pure.</summary>
internal static class PactlInfoParser
{
    private const string ServerNameLabel = "Server Name:";
    private const string DefaultSinkLabel = "Default Sink:";
    private const string NoSinkPlaceholder = "@DEFAULT_SINK@";

    /// <summary>Returns null when there is no <c>Server Name:</c> line (not a valid reply).</summary>
    public static PactlInfo? Parse(string stdout)
    {
        string? server = null;
        string? sink = null;

        foreach (var raw in stdout.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith(ServerNameLabel, System.StringComparison.Ordinal))
                server = line[ServerNameLabel.Length..].Trim();
            else if (line.StartsWith(DefaultSinkLabel, System.StringComparison.Ordinal))
                sink = line[DefaultSinkLabel.Length..].Trim();
        }

        if (string.IsNullOrEmpty(server)) return null;
        if (string.IsNullOrEmpty(sink) || sink == NoSinkPlaceholder) sink = null;
        return new PactlInfo(server, sink);
    }
}
