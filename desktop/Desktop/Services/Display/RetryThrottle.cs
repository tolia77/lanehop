using System;

namespace Desktop.Services.Display;

/// <summary>Spaces out attempts to reopen something that failed.</summary>
internal sealed class RetryThrottle(int spacingMs = RetryThrottle.DefaultSpacingMs, Func<long>? nowMs = null)
{
    /// <summary>At most four attempts a second.</summary>
    public const int DefaultSpacingMs = 250;

    private readonly Func<long> _nowMs = nowMs ?? (() => Environment.TickCount64);
    private long? _lastMs;

    /// <summary>True when an attempt may be made now; the attempt is then counted.</summary>
    public bool TryBegin()
    {
        long now = _nowMs();
        if (_lastMs is { } last && now - last < spacingMs) return false;
        _lastMs = now;
        return true;
    }
}
