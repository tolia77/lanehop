using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using Desktop.Models;

namespace Desktop.Services;

/// <summary>
/// Cross-platform process management service.
/// Lists, kills, and starts processes with safe field access for Linux/Windows compatibility.
/// </summary>
public class ProcessService
{
    private readonly LogService _log;

    public ProcessService(LogService log)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>
    /// Returns all running processes with safe per-field access.
    /// Inaccessible fields (CpuTime, StartTime on Linux system processes) return null.
    /// </summary>
    public List<ProcessInfo> ListProcesses()
    {
        _log.Info("ProcessService.ListProcesses called");

        return Process.GetProcesses()
            .Select(p =>
            {
                try
                {
                    return new ProcessInfo
                    {
                        Pid = p.Id,
                        Name = p.ProcessName,
                        MemoryMB = p.WorkingSet64 / (1024 * 1024),
                        CpuTime = SafeGetCpuTime(p),
                        StartTime = SafeGetStartTime(p)
                    };
                }
                catch (Exception ex)
                {
                    _log.Warning($"ProcessService.ListProcesses: skipped process: {ex.Message}");
                    return null;
                }
            })
            .Where(p => p != null)
            .OrderBy(p => p!.Name, StringComparer.OrdinalIgnoreCase)
            .ToList()!;
    }

    /// <summary>
    /// Kills a process by PID. When force is true, kills the entire process tree.
    /// </summary>
    /// <exception cref="InvalidOperationException">The kill failed; the message is fit for the user.</exception>
    public void KillProcess(int pid, bool force = false)
    {
        _log.Info($"ProcessService.KillProcess called: pid={pid}, force={force}");
        try
        {
            var process = Process.GetProcessById(pid);
            process.Kill(entireProcessTree: force);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Could not kill process {pid}: {Reason(ex)}", ex);
        }
    }

    /// <summary>
    /// Starts a new process and returns its PID, or -1 when the system opened the file
    /// without a new process, e.g. a document in a program that already runs.
    /// </summary>
    /// <exception cref="InvalidOperationException">The start failed; the message is fit for the user.</exception>
    public int StartProcess(string fileName, string arguments = "", bool redirectOutput = false)
    {
        _log.Info($"ProcessService.StartProcess called: fileName={fileName}, arguments={arguments}, redirectOutput={redirectOutput}");
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = !redirectOutput,
                CreateNoWindow = redirectOutput
            };

            if (redirectOutput)
            {
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
            }

            var process = Process.Start(psi);
            var pid = process?.Id ?? -1;
            _log.Info($"ProcessService.StartProcess: started with pid={pid}");
            return pid;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Could not start {fileName}: {Reason(ex)}", ex);
        }
    }

    /// <summary>
    /// The system's own text for its error code: Process.Start wraps it in a long message with the
    /// working directory.
    /// </summary>
    internal static string Reason(Exception ex) =>
        ex is Win32Exception { NativeErrorCode: not 0 } native
            ? new Win32Exception(native.NativeErrorCode).Message
            : ex.Message;

    // Safe Field Accessors

    private static string? SafeGetCpuTime(Process p)
    {
        try
        {
            return p.TotalProcessorTime.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static string? SafeGetStartTime(Process p)
    {
        try
        {
            return p.StartTime.ToString("o");
        }
        catch
        {
            return null;
        }
    }
}
