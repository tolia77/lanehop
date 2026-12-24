using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Desktop.Services.Interfaces;
using Desktop.Services.Video;

namespace Desktop.Services.Display;

/// <summary>
/// Decides for every system when there is no real picture, and reports the screen as unavailable
/// when that lasts. A picture is lost when capturing fails, or when the monitor sleeps and the
/// picture is black or unchanged. Black or unchanged alone is a normal screen.
/// </summary>
internal sealed class WatchedScreen : IScreenCaptureService
{
    /// <summary>Time without a picture after which the screen is reported as unavailable.</summary>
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
    // Layout of a black picture that was new but not passed on. The capture may call it unchanged
    // later, and the caller has never seen it.
    private (int Width, int Height, int Stride)? _withheld;
    // The last picture passed on. The caller keeps it until the next one, so its pixels stay as they are.
    private ScreenFrame? _shown;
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
        var result = _screen.Capture(ReferenceEquals(recycled, _shown) ? null : recycled);
        switch (result.Outcome)
        {
            case ScreenCaptureOutcome.New:
                var frame = result.Frame!;
                bool black = IsBlack(frame);
                // Some systems hand out the same picture as a new one every time.
                if ((black || IsShown(frame)) && IsAsleep())
                {
                    _withheld = black ? (frame.Width, frame.Height, frame.Stride) : null;
                    return ScreenCaptureResult.Lost;
                }
                _withheld = null;
                _shown = frame;
                return result;

            case ScreenCaptureOutcome.Unchanged:
                if (IsAsleep()) return ScreenCaptureResult.Lost;
                if (_withheld is not var (width, height, stride)) return result;
                _withheld = null;
                _shown = new ScreenFrame(width, height, stride); // starts out black
                return ScreenCaptureResult.New(_shown);

            default:
                return result;
        }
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
    private bool IsShown(ScreenFrame frame) =>
        _shown is { } shown
        && (shown.Width, shown.Height, shown.Stride) == (frame.Width, frame.Height, frame.Stride)
        && frame.Pixels.AsSpan().SequenceEqual(shown.Pixels);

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
