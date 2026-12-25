using System.Runtime.InteropServices;

namespace ScreenHelper;

/// <summary>Knows who is in front of the screen. While the login screen shows, that is its own account.</summary>
internal static class ActiveUser
{
    /// <summary>Null when nobody is, or when it is not known.</summary>
    public static uint? Find() => sd_seat_get_active("seat0", 0, out uint uid) >= 0 ? uid : null;

    [DllImport("libsystemd.so.0")]
    private static extern int sd_seat_get_active(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string seat, nint session, out uint uid);
}
