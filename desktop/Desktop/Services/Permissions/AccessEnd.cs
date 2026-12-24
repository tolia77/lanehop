using System;
using System.Threading;

namespace Desktop.Services.Permissions;

/// <summary>Calls back once when the viewer's access runs out. A new end replaces the old one.</summary>
internal sealed class AccessEnd : IDisposable
{
    // A timer cannot wait longer than 49 days, so a later end is approached in steps.
    private static readonly TimeSpan LongestWait = TimeSpan.FromDays(1);

    private readonly object _sync = new();
    private Timer? _timer;
    private bool _disposed;

    /// <param name="after">Null for no end.</param>
    public void Set(TimeSpan? after, Action ended)
    {
        lock (_sync)
        {
            _timer?.Dispose();
            _timer = null;
            if (_disposed || after is not { } wait) return;

            long endMs = Environment.TickCount64 + (long)Math.Max(0, wait.TotalMilliseconds);
            Timer? timer = null;
            timer = new Timer(_ =>
            {
                var left = TimeSpan.FromMilliseconds(endMs - Environment.TickCount64);
                lock (_sync)
                {
                    if (!ReferenceEquals(timer, _timer)) return;
                    if (left > TimeSpan.Zero)
                    {
                        timer!.Change(Shorter(left), Timeout.InfiniteTimeSpan);
                        return;
                    }
                    _timer = null;
                }
                timer!.Dispose();
                ended();
            });
            _timer = timer;
            timer.Change(Shorter(wait), Timeout.InfiniteTimeSpan);
        }
    }

    private static TimeSpan Shorter(TimeSpan wait) =>
        wait < TimeSpan.Zero ? TimeSpan.Zero : wait < LongestWait ? wait : LongestWait;

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }
    }
}
