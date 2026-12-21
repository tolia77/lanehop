using System;
using System.Collections.Generic;
using ReControl.Desktop.Services.Audio;

namespace ReControl.Desktop.Platform.Linux.Audio;

/// <summary>Maps audio-tool stderr to an unavailable reason (contracts/linux-capture.md). Pure.</summary>
internal static class LinuxAudioStderrClassifier
{
    private static readonly string[] ServerUnreachable = { "connection refused", "connection failure", "failed to connect", "host is down" };
    private static readonly string[] MissingDevice = { "no such entity", "does not exist", "target not found" };

    public static AudioUnavailableReason Classify(IEnumerable<string> stderrLines)
    {
        foreach (var line in stderrLines)
        {
            if (ContainsAny(line, ServerUnreachable)) return AudioUnavailableReason.AudioServiceUnavailable;
            if (ContainsAny(line, MissingDevice)) return AudioUnavailableReason.NoDevice;
        }
        return AudioUnavailableReason.Error;
    }

    private static bool ContainsAny(string line, string[] needles)
    {
        foreach (var needle in needles)
            if (line.Contains(needle, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
