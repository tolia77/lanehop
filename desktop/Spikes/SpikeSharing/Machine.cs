using System.Diagnostics;

/// <summary>What the system says about the monitors and the user's session.</summary>
internal static class Machine
{
    public static string State()
    {
        var monitors = Directory.Exists("/sys/class/drm")
            ? Directory.GetDirectories("/sys/class/drm", "card*-*").Where(d => Read(d, "status") == "connected")
                .Select(d => $"{Path.GetFileName(d)} {Read(d, "dpms")}") : [];
        return $"monitors [{string.Join(", ", monitors)}], session [{Session()}]";
    }

    /// <summary>The graphical session of this user, however this program was started.</summary>
    private static string Session()
    {
        string id = Run("loginctl", "show-user", Environment.UserName, "-p", "Display", "--value");
        return id == "" ? "?" : Run("loginctl", "show-session", id, "-p", "State", "-p", "LockedHint").Replace('\n', ' ');
    }

    public static string Run(string program, params string[] arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true })!;
            string output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return output;
        }
        catch (Exception ex)
        {
            return $"({program}: {ex.GetType().Name})";
        }
    }

    public static TimeSpan CpuOf(string name)
    {
        var total = TimeSpan.Zero;
        foreach (var process in Process.GetProcessesByName(name))
            using (process) total += process.TotalProcessorTime;
        return total;
    }

    private static string Read(string folder, string file)
    {
        try { return File.ReadAllText(Path.Combine(folder, file)).Trim(); }
        catch (IOException) { return "?"; }
    }
}
