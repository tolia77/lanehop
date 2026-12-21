using System;
using System.Collections.Generic;

namespace ReControl.Desktop.Services.Audio;

/// <summary>
/// Keeps a fault on an audio hot path (a callback that throws on every frame) from turning
/// into per-frame logging (Phase 48, R48-08 / FR-024–025). Per call-site key, the first
/// failure in a window is logged at Error with its exception; repeats inside the window are
/// only counted, and the next failure after the window first writes one Warn summary with the
/// suppressed count. Thread-safe; the lock is only taken on failures.
/// </summary>
internal sealed class RateLimitedLog
{
    public const int DefaultWindowMs = 30_000;

    private readonly LogService _log;
    private readonly Func<long> _nowMs;
    private readonly int _windowMs;
    private readonly object _sync = new();
    private readonly Dictionary<string, (long WindowStartMs, int Suppressed, string Message)> _keys = new();

    public RateLimitedLog(LogService log, Func<long>? nowMs = null, int windowMs = DefaultWindowMs)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _nowMs = nowMs ?? (() => Environment.TickCount64);
        _windowMs = windowMs > 0 ? windowMs : throw new ArgumentOutOfRangeException(nameof(windowMs));
    }

    public void Error(string key, string message, Exception ex)
    {
        string? summary = null;
        bool log;
        lock (_sync)
        {
            long now = _nowMs();
            if (_keys.TryGetValue(key, out var state) && now - state.WindowStartMs < _windowMs)
            {
                _keys[key] = (state.WindowStartMs, state.Suppressed + 1, state.Message);
                log = false;
            }
            else
            {
                if (state.Suppressed > 0)
                {
                    summary = $"{state.Message}: suppressed {state.Suppressed} repeats in the last {_windowMs / 1000} s";
                }
                _keys[key] = (now, 0, message);
                log = true;
            }
        }

        // LogService takes its own lock; write outside ours.
        if (summary != null) _log.Warning(summary);
        if (log) _log.Error(message, ex);
    }
}
