using System;
using System.IO;
using System.Linq;
using ReControl.Desktop.Services;
using Xunit;

namespace ReControl.Desktop.Tests.Services;

/// <summary>
/// The log FILE must record every level regardless of MinLevel; MinLevel gates only the
/// in-app Logs tab.
///
/// Regression: production ships LogLevel=warn, which previously suppressed the file write
/// too. A field failure was reported with only WARN/ERROR lines on disk, so the INFO trace
/// that explained how the app got there (offers, answers, command dispatch) did not exist.
///
/// Uses the constructor's logDirectory seam rather than XDG_DATA_HOME: environment
/// variables are process-wide and xUnit runs test classes in parallel, which made an
/// env-var-based fixture flaky.
/// </summary>
public class LogServiceFileLevelTests : IDisposable
{
    private readonly string _logDir;

    public LogServiceFileLevelTests()
    {
        _logDir = Path.Combine(Path.GetTempPath(), "recontrol-logsvc-tests-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_logDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_logDir, recursive: true); } catch { }
        GC.SuppressFinalize(this);
    }

    private string LogPath => Path.Combine(_logDir, "recontrol.log");

    [Fact]
    public void FileRecordsEveryLevel_EvenWhenMinLevelIsWarn()
    {
        var log = new LogService("warn", _logDir);

        log.Debug("debug-line-marker");
        log.Info("info-line-marker");
        log.Warning("warn-line-marker");
        log.Error("error-line-marker");

        var contents = File.ReadAllText(LogPath);

        // The whole point: verbose levels reach disk despite MinLevel=Warn.
        Assert.Contains("debug-line-marker", contents);
        Assert.Contains("info-line-marker", contents);
        Assert.Contains("warn-line-marker", contents);
        Assert.Contains("error-line-marker", contents);
    }

    [Fact]
    public void InAppTabStillHonoursMinLevel()
    {
        var log = new LogService("warn", _logDir);

        log.Debug("debug-line-marker");
        log.Info("info-line-marker");
        log.Warning("warn-line-marker");

        var inApp = log.Snapshot();

        // MinLevel=Warn keeps the tab lean — this half of the contract is unchanged.
        Assert.DoesNotContain(inApp, l => l.Contains("debug-line-marker"));
        Assert.DoesNotContain(inApp, l => l.Contains("info-line-marker"));
        Assert.Contains(inApp, l => l.Contains("warn-line-marker"));
    }

    [Fact]
    public void DefaultMinLevelShowsEverythingInTab()
    {
        var log = new LogService(null, _logDir);

        log.Debug("debug-line-marker");
        log.Info("info-line-marker");

        var inApp = log.Snapshot();

        Assert.Contains(inApp, l => l.Contains("debug-line-marker"));
        Assert.Contains(inApp, l => l.Contains("info-line-marker"));
    }
}
