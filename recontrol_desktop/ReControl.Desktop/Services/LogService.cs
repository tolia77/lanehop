using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ReControl.Desktop.Services;

/// <summary>
/// A single timing sample enqueued on the hot path (no lock, no file write).
/// All integer durations are in microseconds unless the field name says otherwise.
/// </summary>
public readonly struct TimingEntry
{
    /// <summary>Monotonic frame sequence counter assigned by the capture loop.</summary>
    public long Seq { get; init; }

    /// <summary>Logical area tag, e.g. "webrtc", "command", "terminal".</summary>
    public string Area { get; init; }

    /// <summary>Event name within the area, e.g. "frame_capture", "frame_encode".</summary>
    public string Event { get; init; }

    /// <summary>Screen-capture stage duration in microseconds.</summary>
    public int CaptureUs { get; init; }

    /// <summary>FFmpeg encode stage duration in microseconds.</summary>
    public int EncodeUs { get; init; }

    /// <summary>Frame-scale stage duration in microseconds (0 if scaling skipped).</summary>
    public int ScaleUs { get; init; }

    /// <summary>Encoded payload size in bytes.</summary>
    public int SentBytes { get; init; }

    /// <summary>Total per-frame pipeline duration in microseconds (optional summary).</summary>
    public int DurationUs { get; init; }

    /// <summary>
    /// Optional key=value metric params.
    /// MUST NOT contain terminal I/O, clipboard contents, or file contents.
    /// Carry metric/identifier data only (e.g. "res=1920x1080 codec=H264").
    /// </summary>
    public string? ParamsText { get; init; }
}

/// <summary>
/// Severity levels, ordered least → most severe. Used to gate which entries appear in
/// the in-app Logs tab; the file records every level regardless. TIMING is ranked at the
/// Debug tier since it is verbose diagnostic telemetry, not an operational severity.
/// </summary>
public enum LogLevel
{
    Debug = 0,
    Info = 1,
    Warn = 2,
    Error = 3,
}

/// <summary>
/// Combined file and in-memory logging service.
/// Consecutive log entries with the same shape are collapsed into one entry with a count.
/// The file records EVERY level unconditionally. <see cref="MinLevel"/> gates only the
/// in-app Logs tab, so a production LogLevel=warn still leaves a complete on-disk trace.
/// </summary>
public sealed class LogService
{
    private const int MaxMemoryEntries = 1000;
    private const long MaxLogFileSize = 5 * 1024 * 1024; // 5MB

    /// <summary>
    /// Minimum severity shown in the in-app Logs tab. Initialized from the LOG_LEVEL env
    /// var (debug|info|warn|error; default Debug = show everything). Settable at runtime
    /// (e.g. from SettingsWindow). Production builds set LOG_LEVEL=warn to keep the tab
    /// free of the high-frequency per-event Info logging that fires during streaming
    /// (ICE candidates, command dispatch).
    ///
    /// This does NOT affect the log file, which always records every level — post-mortem
    /// diagnosis needs the full trace, not just the entries that were already alarming.
    /// </summary>
    public LogLevel MinLevel { get; set; }

    private readonly string _logPath;
    private readonly object _fileLock = new();
    private readonly object _memoryLock = new();
    private readonly List<string> _memoryLog = new(MaxMemoryEntries);

    // Lock-free timing accumulator — safe to Enqueue from the capture thread at frame rate.
    // Drained by DrainTiming() once per second on the stats tick (never on the hot path).
    private readonly ConcurrentQueue<TimingEntry> _timingQueue = new();

    private static readonly JsonSerializerOptions TimingJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // Collapse tracking: consecutive identical-shape messages replace the last entry
    private string? _lastCollapseKey;
    private int _lastCollapseCount;

    // Strips UUIDs, hex strings, and numbers to produce a stable "shape" for comparison
    private static readonly Regex CollapseRegex = new(
        @"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|\b\d+\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Raised when a log entry is added or updated in the in-memory buffer.
    /// The bool parameter is true if the entry replaces the previous one (collapsed).
    /// </summary>
    public event Action<string, bool>? LogAdded;

    /// <param name="minLevel">debug | info | warn | error; null/unknown shows everything in the Logs tab.</param>
    /// <param name="logDirectory">
    /// Overrides the per-platform log directory. Test seam — production passes null and
    /// gets LOCALAPPDATA (Windows) or XDG_DATA_HOME/~/.local/share (otherwise).
    /// </param>
    public LogService(string? minLevel = null, string? logDirectory = null)
    {
        string logDir;

        if (logDirectory != null)
        {
            logDir = logDirectory;
        }
        else if (OperatingSystem.IsWindows())
        {
            logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "recontrol");
        }
        else
        {
            logDir = Path.Combine(
                Environment.GetEnvironmentVariable("XDG_DATA_HOME")
                    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share"),
                "recontrol");
        }

        try
        {
            Directory.CreateDirectory(logDir);
        }
        catch
        {
            logDir = Path.GetTempPath();
        }

        _logPath = Path.Combine(logDir, "recontrol.log");

        MinLevel = ParseLevel(minLevel);
    }

    /// <summary>Parse a LOG_LEVEL string to a <see cref="LogLevel"/>; unknown/empty → Debug (record all).</summary>
    private static LogLevel ParseLevel(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "info" => LogLevel.Info,
        "warn" or "warning" => LogLevel.Warn,
        "error" => LogLevel.Error,
        _ => LogLevel.Debug,
    };

    /// <summary>Map a written level tag to its severity rank. TIMING/DEBUG rank lowest (most verbose).</summary>
    private static LogLevel RankOf(string level) => level switch
    {
        "INFO" => LogLevel.Info,
        "WARN" => LogLevel.Warn,
        "ERROR" => LogLevel.Error,
        _ => LogLevel.Debug, // DEBUG, TIMING, and any unknown tag
    };

    public void Info(string message) => Write("INFO", message);

    public void Debug(string message) => Write("DEBUG", message);

    public void Warning(string message) => Write("WARN", message);

    public void Error(string message) => Write("ERROR", message);

    public void Error(string context, Exception ex) =>
        Write("ERROR", $"{context}: {ex}");

    public IReadOnlyList<string> Snapshot()
    {
        lock (_memoryLock)
        {
            return _memoryLog.ToArray();
        }
    }

    public void ClearMemory()
    {
        lock (_memoryLock)
        {
            _memoryLog.Clear();
            _lastCollapseKey = null;
            _lastCollapseCount = 0;
        }
    }

    private static string GetCollapseKey(string message)
    {
        return CollapseRegex.Replace(message, "#");
    }

    // -------------------------------------------------------------------------
    // Hot-path timing channel (lock-free accumulate, drain on stats tick)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Enqueue a timing sample from the capture loop.
    /// This method is lock-free and MUST NOT be changed to acquire _fileLock,
    /// call File.AppendAllText, or call Write/Info/Debug — doing so would add
    /// 0.5–5 ms of file-write overhead to every captured frame.
    /// </summary>
    public void EnqueueTiming(in TimingEntry entry)
    {
        _timingQueue.Enqueue(entry);
    }

    /// <summary>Test seam: the pending timing entries, without draining them.</summary>
    internal IReadOnlyList<TimingEntry> PeekTimingForTest() => _timingQueue.ToArray();

    /// <summary>
    /// Drain all pending timing entries, compute per-(area,event) aggregates, and write
    /// one structured JSONL line per group through the existing rotating file sink.
    /// Called by WebRtcService on its 1-second stats tick — NOT on the hot path.
    /// </summary>
    public void DrainTiming()
    {
        // Dequeue all pending entries into a local list.
        var entries = new List<TimingEntry>();
        while (_timingQueue.TryDequeue(out var entry))
            entries.Add(entry);

        if (entries.Count == 0)
            return;

        // Group by (area, event) and compute min/mean/max for each numeric metric.
        var groups = entries
            .GroupBy(e => (e.Area ?? string.Empty, e.Event ?? string.Empty));

        foreach (var group in groups)
        {
            var list = group.ToList();
            int count = list.Count;

            // Only aggregate fields that have at least one non-zero value, so JSONL lines
            // produced by non-streaming areas (where CaptureUs/EncodeUs are 0) stay compact.
            int minCapture = list.Min(e => e.CaptureUs);
            int maxCapture = list.Max(e => e.CaptureUs);
            int meanCapture = (int)list.Average(e => e.CaptureUs);

            int minEncode = list.Min(e => e.EncodeUs);
            int maxEncode = list.Max(e => e.EncodeUs);
            int meanEncode = (int)list.Average(e => e.EncodeUs);

            int minScale = list.Min(e => e.ScaleUs);
            int maxScale = list.Max(e => e.ScaleUs);
            int meanScale = (int)list.Average(e => e.ScaleUs);

            int minBytes = list.Min(e => e.SentBytes);
            int maxBytes = list.Max(e => e.SentBytes);
            int meanBytes = (int)list.Average(e => e.SentBytes);

            int minDuration = list.Min(e => e.DurationUs);
            int maxDuration = list.Max(e => e.DurationUs);
            int meanDuration = (int)list.Average(e => e.DurationUs);

            long minSeq = list.Min(e => e.Seq);
            long maxSeq = list.Max(e => e.Seq);

            // Params are text, so they cannot be aggregated: keep each distinct value.
            var paramTexts = list
                .Select(e => e.ParamsText)
                .Where(p => !string.IsNullOrEmpty(p))
                .Distinct()
                .ToArray();

            var aggregate = new
            {
                t = DateTime.UtcNow.ToString("O"),
                area = group.Key.Item1,
                @event = group.Key.Item2,
                count,
                seqMin = minSeq,
                seqMax = maxSeq,
                captureUs = new { min = minCapture, mean = meanCapture, max = maxCapture },
                encodeUs = new { min = minEncode, mean = meanEncode, max = maxEncode },
                scaleUs = new { min = minScale, mean = meanScale, max = maxScale },
                sentBytes = new { min = minBytes, mean = meanBytes, max = maxBytes },
                durationUs = new { min = minDuration, mean = meanDuration, max = maxDuration },
                @params = paramTexts.Length > 0 ? paramTexts : null,
            };

            var jsonLine = JsonSerializer.Serialize(aggregate, TimingJsonOptions);
            Write("TIMING", jsonLine);
        }
    }

    // -------------------------------------------------------------------------
    // Log export (writes a downloadable file)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Writes the current in-memory log snapshot plus the on-disk log file contents to a
    /// timestamped JSONL file on the user's Desktop, then returns the written path.
    /// This method is NOT on the hot path — acquiring _fileLock to read the log file is
    /// acceptable here.  Any I/O failure is swallowed so an export error never crashes the app.
    /// </summary>
    public string ExportToFile()
    {
        var timestamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
        var desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        var exportPath = Path.Combine(desktopDir, $"recontrol-log-{timestamp}.jsonl");

        try
        {
            // Build the snapshot from the in-memory ring (already under _memoryLock inside Snapshot()).
            var memoryLines = Snapshot();

            var sb = new StringBuilder();

            // In-memory entries first (most recent activity, human-readable log lines).
            foreach (var line in memoryLines)
                sb.AppendLine(line);

            // Append the current on-disk log file under _fileLock so rotation cannot interleave.
            lock (_fileLock)
            {
                if (File.Exists(_logPath))
                {
                    sb.Append(File.ReadAllText(_logPath, Encoding.UTF8));
                }
            }

            File.WriteAllText(exportPath, sb.ToString(), Encoding.UTF8);
        }
        catch
        {
            // Swallow export errors — return the attempted path so the caller knows where
            // the write was aimed even if it failed.
        }

        return exportPath;
    }

    private void Write(string level, string message)
    {
        // The FILE always records every level, including Debug/Info, regardless of
        // MinLevel. Post-mortem diagnosis needs the full trace — a production log that
        // starts at Warn hides exactly the sequence (offers, answers, command dispatch)
        // that explains how the app reached the failure it did report.
        //
        // MinLevel gates ONLY the in-app Logs tab (the in-memory buffer below), which is
        // what production keeps lean at LogLevel=warn.
        var visibleInApp = RankOf(level) >= MinLevel;

        var key = GetCollapseKey(message);

        if (visibleInApp)
        {
            AppendToMemoryLog(level, message, key);
        }

        // Write to file (always, uncollapsed, every level)
        var fileLine = $"[{DateTime.UtcNow:O}] [{level}] {message}";
        try
        {
            lock (_fileLock)
            {
                RotateIfNeeded();
                File.AppendAllText(_logPath, fileLine + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch
        {
            // Swallow file logging errors
        }
    }

    /// <summary>
    /// Append to the in-memory buffer that backs the in-app Logs tab, collapsing
    /// consecutive same-shape entries. Only reached for entries at or above
    /// <see cref="MinLevel"/> — the file write in <see cref="Write"/> is unconditional.
    /// </summary>
    private void AppendToMemoryLog(string level, string message, string key)
    {
        lock (_memoryLock)
        {
            if (key == _lastCollapseKey && _memoryLog.Count > 0)
            {
                // Same shape as previous — replace last entry, bump count
                _lastCollapseCount++;
                var line = $"[{DateTime.UtcNow:O}] [{level}] {message} (x{_lastCollapseCount})";
                _memoryLog[_memoryLog.Count - 1] = line;
                try { LogAdded?.Invoke(line, true); } catch { }
            }
            else
            {
                // Different shape — new entry
                _lastCollapseKey = key;
                _lastCollapseCount = 1;
                var line = $"[{DateTime.UtcNow:O}] [{level}] {message}";

                if (_memoryLog.Count >= MaxMemoryEntries)
                    _memoryLog.RemoveAt(0);
                _memoryLog.Add(line);
                try { LogAdded?.Invoke(line, false); } catch { }
            }
        }
    }

    private void RotateIfNeeded()
    {
        try
        {
            if (!File.Exists(_logPath)) return;

            var info = new FileInfo(_logPath);
            if (info.Length < MaxLogFileSize) return;

            var backupPath = _logPath + ".1";
            if (File.Exists(backupPath))
                File.Delete(backupPath);

            File.Move(_logPath, backupPath);
        }
        catch
        {
            // Ignore rotation errors
        }
    }
}
