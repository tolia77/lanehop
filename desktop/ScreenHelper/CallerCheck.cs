using System.Runtime.InteropServices;
using HelperProtocol;

namespace ScreenHelper;

/// <summary>Answers only the installed app, and only while its user is the one in front of the screen.</summary>
internal sealed class CallerCheck(string appPath, Func<uint?> activeUser)
{
    public ReplyStatus Check(Caller caller)
    {
        if (!IsInstalledApp(caller.Pid)) return ReplyStatus.OtherProgram;
        return activeUser() == caller.Uid ? ReplyStatus.Ok : ReplyStatus.OtherUser;
    }

    /// <summary>
    /// Compares the files themselves: in a mount namespace of its own, any program can be made to
    /// have the app's path. A process in another PID namespace is refused, because there an ordinary
    /// user can send messages in the name of another process.
    /// </summary>
    private bool IsInstalledApp(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            return Identify(appPath) is { } app
                && Identify($"/proc/{pid}/exe") == app
                && new FileInfo($"/proc/{pid}/ns/pid").LinkTarget is { } space
                && space == new FileInfo("/proc/self/ns/pid").LinkTarget;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // the process has ended
        }
    }

    private static unsafe (uint Major, uint Minor, ulong Inode)? Identify(string path)
    {
        // struct statx is the same on every architecture, unlike struct stat.
        const int currentDirectory = -100;
        const uint inodeField = 0x100;
        byte* info = stackalloc byte[256];
        if (statx(currentDirectory, path, 0, inodeField, info) != 0) return null;
        return (*(uint*)(info + 136), *(uint*)(info + 140), *(ulong*)(info + 32));
    }

    [DllImport("libc")]
    private static extern unsafe int statx(
        int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte* info);
}
