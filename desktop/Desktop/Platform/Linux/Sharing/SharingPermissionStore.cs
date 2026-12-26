using System;
using System.IO;
using System.Text.Json;
using Desktop.Services;

namespace Desktop.Platform.Linux.Sharing;

/// <param name="Token">What the desktop recognizes the permission by. Never goes into a log.</param>
/// <param name="Control">Whether mouse and keyboard were allowed as well.</param>
/// <param name="InsteadOfHelper">
/// The helper was there at that time, but could not read the graphics card. Its input works even so.
/// </param>
internal sealed record SharingPermission(string Token, bool Control, bool InsteadOfHelper = false);

/// <summary>Keeps the permission to share the screen in a file that only its owner can read.</summary>
internal sealed class SharingPermissionStore(string path, LogService log)
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>Beside the sign-in of the app.</summary>
    public static string DefaultPath()
    {
        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrEmpty(dataHome))
            dataHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        return Path.Combine(dataHome, "lanehop", "sharing.json");
    }

    public SharingPermission? Load()
    {
        try
        {
            if (!File.Exists(path)) return null;
            var stored = JsonSerializer.Deserialize<SharingPermission>(File.ReadAllBytes(path));
            return string.IsNullOrEmpty(stored?.Token) ? null : stored;
        }
        catch (Exception ex)
        {
            Problem("read", ex);
            return null;
        }
    }

    /// <summary>Null forgets it.</summary>
    public void Save(SharingPermission? permission)
    {
        try
        {
            if (permission == null)
            {
                File.Delete(path);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // A new file, so that nobody can have opened it before, and never a half-written one.
            string next = path + ".new";
            File.Delete(next);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = OwnerOnly;
            using (var file = new FileStream(next, options)) JsonSerializer.Serialize(file, permission);
            File.Move(next, path, overwrite: true);
        }
        catch (DirectoryNotFoundException) when (permission == null)
        {
        }
        catch (Exception ex)
        {
            Problem(permission == null ? "deleted" : "stored", ex);
        }
    }

    private void Problem(string what, Exception ex) =>
        log.Warning($"Screen sharing: the permission cannot be {what}: {ex.GetType().Name}");
}
