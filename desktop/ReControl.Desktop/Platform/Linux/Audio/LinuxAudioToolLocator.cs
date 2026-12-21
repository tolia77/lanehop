using System;
using System.IO;

namespace ReControl.Desktop.Platform.Linux.Audio;

/// <summary>Which recorder Linux capture uses (data-model § Capture backend).</summary>
internal enum LinuxCaptureBackend
{
    /// <summary>Neither tool set is installed → <c>not_supported</c>.</summary>
    None,
    /// <summary><c>parec</c> + <c>pactl</c>: native PulseAudio and PipeWire via pipewire-pulse.</summary>
    PulseProtocol,
    /// <summary><c>pw-record</c>: PipeWire without the Pulse client tools.</summary>
    PipeWireNative,
}

/// <summary>Absolute tool paths found on <c>PATH</c>.</summary>
internal sealed record LinuxAudioTools(LinuxCaptureBackend Backend, string? Parec, string? Pactl, string? PwRecord);

/// <summary>
/// Finds the audio-server tools on <c>PATH</c> (R46-05 step 1). Pure apart from
/// <see cref="FromEnvironment"/>. Re-run on every start/recovery so a later install is picked up.
/// </summary>
internal sealed class LinuxAudioToolLocator
{
    private readonly string? _pathEnv;
    private readonly Func<string, bool> _isExecutable;

    public LinuxAudioToolLocator(string? pathEnv, Func<string, bool> isExecutable)
    {
        _pathEnv = pathEnv;
        _isExecutable = isExecutable ?? throw new ArgumentNullException(nameof(isExecutable));
    }

    public static LinuxAudioToolLocator FromEnvironment() =>
        new(Environment.GetEnvironmentVariable("PATH"), IsExecutableFile);

    public LinuxAudioTools Locate()
    {
        var parec = Find("parec");
        var pactl = Find("pactl");
        var pwRecord = Find("pw-record");

        var backend = parec != null && pactl != null ? LinuxCaptureBackend.PulseProtocol
            : pwRecord != null ? LinuxCaptureBackend.PipeWireNative
            : LinuxCaptureBackend.None;
        return new LinuxAudioTools(backend, parec, pactl, pwRecord);
    }

    private string? Find(string name)
    {
        if (string.IsNullOrEmpty(_pathEnv)) return null;
        foreach (var dir in _pathEnv.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!dir.StartsWith('/')) continue; // never resolve tools relative to the working directory
            var candidate = dir.EndsWith('/') ? dir + name : dir + "/" + name;
            if (_isExecutable(candidate)) return candidate;
        }
        return null;
    }

    private static bool IsExecutableFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            if (OperatingSystem.IsWindows()) return false;
            return (File.GetUnixFileMode(path) & UnixFileMode.UserExecute) != 0;
        }
        catch
        {
            return false;
        }
    }
}
