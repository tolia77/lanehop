using System;

namespace ReControl.Desktop.Services.Audio;

/// <summary>
/// Decides when silence frames are due because the capture source has stopped delivering
/// data — WASAPI loopback stops calling back entirely while nothing plays (Phase 45 R45-03,
/// ACAP-03). While data flows the device clock drives output and nothing is due; once no data
/// has arrived for <c>gapThresholdMs</c>, one frame is due per <c>frameIntervalMs</c>. After a
/// long stall the catch-up is capped at <see cref="MaxCatchUpFrames"/> instead of bursting.
/// Pure: the caller supplies the clock. Not thread-safe (callers serialize).
/// </summary>
public sealed class SilenceGapWatchdog
{
    public const int MaxCatchUpFrames = 5;

    private readonly int _gapThresholdMs;
    private readonly int _frameIntervalMs;
    private long _lastDataMs;
    private long _nextDueMs;

    public SilenceGapWatchdog(int gapThresholdMs = 40, int frameIntervalMs = 20)
    {
        if (gapThresholdMs <= 0) throw new ArgumentOutOfRangeException(nameof(gapThresholdMs));
        if (frameIntervalMs <= 0) throw new ArgumentOutOfRangeException(nameof(frameIntervalMs));
        _gapThresholdMs = gapThresholdMs;
        _frameIntervalMs = frameIntervalMs;
    }

    /// <summary>Starts a fresh gap measurement, treating <paramref name="nowMs"/> as the last data time.</summary>
    public void Reset(long nowMs) => NoteData(nowMs);

    /// <summary>Records that real captured data arrived.</summary>
    public void NoteData(long nowMs)
    {
        _lastDataMs = nowMs;
        _nextDueMs = nowMs + _gapThresholdMs;
    }

    /// <summary>Returns how many silence frames are due at <paramref name="nowMs"/> and consumes them.</summary>
    public int SilenceFramesDue(long nowMs)
    {
        if (nowMs < _nextDueMs) return 0;

        long due = (nowMs - _nextDueMs) / _frameIntervalMs + 1;
        if (due > MaxCatchUpFrames)
        {
            // Drop the backlog: resume the cadence from now rather than replaying it.
            _nextDueMs = nowMs + _frameIntervalMs;
            return MaxCatchUpFrames;
        }

        _nextDueMs += due * _frameIntervalMs;
        return (int)due;
    }

    /// <summary>Milliseconds since real data last arrived (diagnostics only).</summary>
    public long MsSinceData(long nowMs) => nowMs - _lastDataMs;
}
