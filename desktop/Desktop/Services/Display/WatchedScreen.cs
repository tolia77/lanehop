using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Desktop.Services.Interfaces;
using Desktop.Services.Video;

namespace Desktop.Services.Display;

/// <summary>
/// Decides for every system when there is no real picture, and reports the screen as unavailable
/// when that lasts. A picture is lost when capturing fails, or when the monitor sleeps and the
/// picture is black or unchanged. Black or unchanged alone is a normal screen. After a reported
/// loss a sleeping monitor has to keep changing its picture before it counts as back, so that a
/// single redraw, such as a clock tick, does not.
/// </summary>
internal sealed class WatchedScreen : IScreenCaptureService
{
    /// <summary>
    /// Time without a picture after which the screen is reported as unavailable. A sleeping monitor
    /// has to change its picture for as long, never this long apart, to be available again.
    /// </summary>
    public const int ReportAfterMs = 2000;

    /// <summary>A longer pause between attempts means nobody was watching, so the time starts again.</summary>
    public const int MaxPauseMs = 1000;

    private static readonly CapabilityStatus NoPicture = CapabilityStatus.Unavailable(UnavailableReason.NoPicture);

    private readonly IScreenCaptureService _screen;
    private readonly IDisplayPower? _power;
    private readonly LogService _log;
    private readonly Func<long> _nowMs;
    private readonly object _sync = new();
    private long? _lostSinceMs;
    private long? _lastAttemptMs;
    // A picture that was new but not passed on. The capture may call it unchanged later, and the
    // caller has never seen it.
    private ScreenFrame? _withheld;
    // The last picture taken, passed on or not. Nobody else may write to it.
    private ScreenFrame? _last;
    // Our own buffer, so that watching a sleeping monitor does not need a new one every time.
    private ScreenFrame? _spare;
    // Since when a sleeping monitor keeps changing its picture, and when it last did.
    private long _changingSinceMs;
    private long? _lastChangeMs;
    private volatile bool _reportedLost;

    /// <param name="power">Null when the system does not tell; the monitor then counts as on.</param>
    public WatchedScreen(
        IScreenCaptureService screen, IDisplayPower? power, LogService log, Func<long>? nowMs = null)
    {
        _screen = screen;
        _power = power;
        _log = log;
        _nowMs = nowMs ?? (() => Environment.TickCount64);
    }

    /// <summary>Only follows the screen while pictures are taken; keeps its last value in between.</summary>
    public CapabilityStatus Status => _reportedLost ? NoPicture : CapabilityStatus.Available;

    /// <summary>Raised after <see cref="Status"/> changed, on the thread that takes pictures.</summary>
    public event Action? StatusChanged;

    public ScreenCaptureResult Capture(ScreenFrame? recycled = null)
    {
        var result = ScreenCaptureResult.Lost;
        bool changed = false;
        try
        {
            lock (_sync)
            {
                if (_nowMs() - _lastAttemptMs > MaxPauseMs) _lostSinceMs = null;
                try
                {
                    result = TakePicture(recycled);
                }
                finally
                {
                    // Also when capturing threw: that is a loss too.
                    changed = Record(result.Outcome == ScreenCaptureOutcome.Lost);
                }
            }
        }
        finally
        {
            if (changed) Report();
        }
        return result;
    }

    private ScreenCaptureResult TakePicture(ScreenFrame? recycled)
    {
        var callers = recycled;
        if (recycled is null || ReferenceEquals(recycled, _last)) (recycled, _spare) = (_spare, null);
        var result = _screen.Capture(recycled);
        switch (result.Outcome)
        {
            case ScreenCaptureOutcome.New:
                var frame = result.Frame!;
                // Some systems hand out the same picture as a new one every time.
                bool same = IsLast(frame);
                bool still = same || IsBlack(frame);
                if ((still || _reportedLost) && IsAsleep() && (still || !KeepsChanging()))
                {
                    if (!same) _last = _withheld = frame;
                    else if (!ReferenceEquals(frame, callers)) _spare = frame;
                    return ScreenCaptureResult.Lost;
                }
                _last = frame;
                _withheld = null;
                return result;

            case ScreenCaptureOutcome.Unchanged:
                if (IsAsleep()) return ScreenCaptureResult.Lost;
                if (_withheld is not { } withheld) return result;
                _withheld = null;
                return ScreenCaptureResult.New(withheld);

            default:
                return result;
        }
    }

    /// <summary>Call for every changed picture of a sleeping monitor after a reported loss.</summary>
    private bool KeepsChanging()
    {
        long now = _nowMs();
        if (_lastChangeMs is not { } last || now - last >= ReportAfterMs) _changingSinceMs = now;
        _lastChangeMs = now;
        return now - _changingSinceMs >= ReportAfterMs;
    }

    private bool IsAsleep() => _power is { IsAsleep: true };

    /// <summary>Returns true when the status changed.</summary>
    private bool Record(bool lost)
    {
        long now = _nowMs();
        _lastAttemptMs = now;
        if (lost)
        {
            _lostSinceMs ??= now;
            if (_reportedLost || now - _lostSinceMs < ReportAfterMs) return false;
        }
        else
        {
            _lostSinceMs = null;
            if (!_reportedLost) return false;
        }
        _reportedLost = lost;
        return true;
    }

    private void Report()
    {
        _log.Info($"Screen: {Status}");
        StatusChanged?.Invoke();
    }

    /// <summary>Stops at the first difference, so a moving picture costs little.</summary>
    private bool IsLast(ScreenFrame frame) =>
        _last is { } last
        && (last.Width, last.Height, last.Stride) == (frame.Width, frame.Height, frame.Stride)
        && frame.Pixels.AsSpan().SequenceEqual(last.Pixels);

    /// <summary>Stops at the first pixel that is not black, so an ordinary picture costs nothing.</summary>
    private static bool IsBlack(ScreenFrame frame)
    {
        const uint colors = 0x00FFFFFF; // the fourth byte is unused and can hold anything
        var mask = new Vector<uint>(colors);
        for (int y = 0; y < frame.Height; y++)
        {
            var row = MemoryMarshal.Cast<byte, uint>(frame.Pixels.AsSpan(y * frame.Stride, frame.Width * 4));
            var blocks = MemoryMarshal.Cast<uint, Vector<uint>>(row);
            foreach (var block in blocks)
                if ((block & mask) != Vector<uint>.Zero) return false;
            foreach (uint pixel in row[(blocks.Length * Vector<uint>.Count)..])
                if ((pixel & colors) != 0) return false;
        }
        return true;
    }

    public void Dispose()
    {
        try { _screen.Dispose(); }
        finally { _power?.Dispose(); }
    }
}
