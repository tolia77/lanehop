using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using FluentAssertions;
using ReControl.Desktop.Services;

namespace ReControl.Desktop.Tests.Services;

/// <summary>Timing params must reach the log file, not only the in-memory queue.</summary>
public sealed class LogServiceTimingParamsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "recontrol-log-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private JsonElement DrainSingle(params TimingEntry[] entries)
    {
        var log = new LogService(logDirectory: _dir);
        foreach (var e in entries) log.EnqueueTiming(e);
        log.DrainTiming();
        var line = File.ReadAllLines(Path.Combine(_dir, "recontrol.log")).Single(l => l.Contains("[TIMING]"));
        return JsonDocument.Parse(line[line.IndexOf('{')..]).RootElement;
    }

    [Fact]
    public void Drained_line_keeps_the_params_of_every_entry()
    {
        var json = DrainSingle(
            new TimingEntry { Area = "audio", Event = "self_heal", ParamsText = "attempt=1 gap_ms=2000 outcome=restarted" },
            new TimingEntry { Area = "audio", Event = "self_heal", ParamsText = "attempt=2 gap_ms=2100 outcome=restarted" });

        json.GetProperty("params").EnumerateArray().Select(p => p.GetString()).Should().Equal(
            "attempt=1 gap_ms=2000 outcome=restarted",
            "attempt=2 gap_ms=2100 outcome=restarted");
    }

    [Fact]
    public void Entries_without_params_add_no_params_field()
    {
        var json = DrainSingle(new TimingEntry { Area = "webrtc", Event = "frame", CaptureUs = 10 });

        json.TryGetProperty("params", out _).Should().BeFalse();
    }
}
