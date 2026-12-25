using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Desktop.Services.Display;

namespace Desktop.Platform.Linux.Sharing;

/// <summary>
/// The kernel's word on whether the monitors are switched on. The one that is shared is not known by
/// name, so they count as asleep only when none is on.
/// </summary>
internal sealed class KernelDisplayPower(string directory = "/sys/class/drm") : IDisplayPower
{
    private const int KeepMs = 200;
    private long? _readAtMs;
    private bool _asleep;

    public bool IsAsleep
    {
        get
        {
            long now = Environment.TickCount64;
            if (_readAtMs is { } last && now - last < KeepMs) return _asleep;
            _readAtMs = now;
            return _asleep = Read();
        }
    }

    private bool Read()
    {
        try
        {
            var states = Directory.GetDirectories(directory, "card*-*")
                .Where(connector => ReadWord(connector, "status") == "connected")
                .Select(connector => ReadWord(connector, "dpms"))
                .ToList();
            return states.Count > 0 && !states.Contains("On");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string ReadWord(string connector, string file) => File.ReadAllText(Path.Combine(connector, file)).Trim();

    public void Dispose()
    {
    }
}

/// <summary>Knows whether this user is the one in front of the screen.</summary>
internal static class SeatState
{
    private const int NobodyIsActive = -61; // -ENODATA

    /// <summary>True as well when the system does not tell.</summary>
    public static bool IsUserInFront()
    {
        try
        {
            int result = sd_seat_get_active("seat0", 0, out uint uid);
            return result >= 0 ? uid == geteuid() : result != NobodyIsActive;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return true;
        }
    }

    [DllImport("libsystemd.so.0")]
    private static extern int sd_seat_get_active(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string seat, nint session, out uint uid);

    [DllImport("libc")] private static extern uint geteuid();
}
