using System;
using System.Collections.Generic;
using System.IO;

namespace ReControl.Desktop.Platform.Linux.Audio;

/// <summary>
/// Starts child processes for Linux audio capture (Phase 46, R46-12). A seam so the capture
/// service's whole state machine can be unit-tested with a scripted fake on any OS.
/// </summary>
internal interface IProcessLauncher
{
    /// <summary>
    /// Starts <paramref name="fileName"/> with <paramref name="args"/> passed as discrete arguments
    /// (never through a shell). <paramref name="extraEnv"/> is added on top of the inherited
    /// environment.
    /// </summary>
    /// <exception cref="ToolNotFoundException">The file does not exist or is not executable.</exception>
    IChildProcess Start(string fileName, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> extraEnv);
}

/// <summary>A running child process with redirected stdout/stderr and closed stdin.</summary>
internal interface IChildProcess : IDisposable
{
    /// <summary>Raw stdout bytes; reads return 0 at EOF (process exited or killed).</summary>
    Stream Stdout { get; }

    /// <summary>The last (at most 4) stderr lines.</summary>
    IReadOnlyList<string> StderrTail { get; }

    bool HasExited { get; }

    /// <summary>Exit code once exited, otherwise null.</summary>
    int? ExitCode { get; }

    /// <summary>Raised once when the process exits, off the caller's thread.</summary>
    event Action? Exited;

    /// <summary>
    /// Waits up to <paramref name="milliseconds"/> for exit. Returns true when exited; stderr
    /// output is fully collected by the time it returns true.
    /// </summary>
    bool WaitForExit(int milliseconds);

    /// <summary>Kills the process. Idempotent; returns after exit or ~1 s.</summary>
    void Kill();
}

/// <summary>The requested tool is missing or not executable.</summary>
internal sealed class ToolNotFoundException : Exception
{
    public ToolNotFoundException(string fileName, Exception? inner = null)
        : base($"Audio tool not found or not executable: {fileName}", inner)
    {
    }
}
