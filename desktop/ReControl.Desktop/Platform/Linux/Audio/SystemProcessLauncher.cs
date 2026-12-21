using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace ReControl.Desktop.Platform.Linux.Audio;

/// <summary>
/// <see cref="IProcessLauncher"/> over <see cref="Process"/>. Deliberately thin: it is only
/// covered by the live Linux checks (quickstart L1–L9).
/// </summary>
internal sealed class SystemProcessLauncher : IProcessLauncher
{
    public IChildProcess Start(string fileName, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> extraEnv)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        foreach (var (key, value) in extraEnv) psi.Environment[key] = value;

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var child = new SystemChildProcess(process);
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            process.Dispose();
            throw new ToolNotFoundException(fileName, ex);
        }

        try { process.StandardInput.Close(); } catch { /* already gone */ }
        process.BeginErrorReadLine();
        return child;
    }

    private sealed class SystemChildProcess : IChildProcess
    {
        private const int TailLines = 4;
        private readonly Process _process;
        private readonly Queue<string> _stderr = new();
        private int _disposed;

        public SystemChildProcess(Process process)
        {
            _process = process;
            _process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                lock (_stderr)
                {
                    _stderr.Enqueue(e.Data);
                    while (_stderr.Count > TailLines) _stderr.Dequeue();
                }
            };
            _process.Exited += (_, _) =>
            {
                try { Exited?.Invoke(); } catch { /* handlers contain their own errors */ }
            };
        }

        public Stream Stdout => _process.StandardOutput.BaseStream;

        public IReadOnlyList<string> StderrTail
        {
            get { lock (_stderr) return _stderr.ToArray(); }
        }

        public bool HasExited
        {
            get { try { return _process.HasExited; } catch { return true; } }
        }

        public int? ExitCode
        {
            get { try { return _process.HasExited ? _process.ExitCode : null; } catch { return null; } }
        }

        public event Action? Exited;

        public bool WaitForExit(int milliseconds)
        {
            try
            {
                if (!_process.WaitForExit(milliseconds)) return false;
                _process.WaitForExit(); // drains the async stderr reader
                return true;
            }
            catch
            {
                return true;
            }
        }

        public void Kill()
        {
            try
            {
                if (!_process.HasExited) _process.Kill(entireProcessTree: false);
            }
            catch { /* already exited */ }
            WaitForExit(1000);
        }

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _disposed, 1) == 1) return;
            Kill();
            try { _process.Dispose(); } catch { /* ignore */ }
        }
    }
}
