using System.Threading;

namespace ReControl.Desktop.Services.Video;

/// <summary>
/// Decides when the capture loop must send a full picture even though the screen has not
/// changed. Unchanged frames are skipped, so a viewer that misses the first picture would
/// otherwise stay black until something moves on the remote screen.
/// </summary>
/// <remarks>
/// <see cref="Request"/> may be called from any thread. The other members belong to the capture
/// loop, which supplies its own clock.
/// </remarks>
internal sealed class KeyframeScheduler
{
    /// <summary>Repeats after the loop starts, in case the viewer was not ready for the first picture.</summary>
    public static readonly int[] StartupStepsMs = { 300, 1000, 2500 };

    /// <summary>Full pictures are large; a burst of requests is answered at most this often.</summary>
    public const int MinSpacingMs = 500;

    private int _requested;
    private int _nextStep;
    private long? _lastMs;

    /// <summary>Asks for a full picture as soon as spacing allows.</summary>
    public void Request() => Interlocked.Exchange(ref _requested, 1);

    /// <summary>Call when the capture loop starts with a fresh clock.</summary>
    public void Restart()
    {
        _nextStep = 0;
        _lastMs = null;
    }

    /// <summary>True when a full picture must be sent now; consumes whatever made it due.</summary>
    public bool TakeDue(long nowMs)
    {
        if (_lastMs is { } last && nowMs - last < MinSpacingMs) return false;

        bool startup = false;
        while (_nextStep < StartupStepsMs.Length && nowMs >= StartupStepsMs[_nextStep])
        {
            _nextStep++;
            startup = true;
        }

        bool requested = Interlocked.Exchange(ref _requested, 0) == 1;
        if (!startup && !requested) return false;

        _lastMs = nowMs;
        return true;
    }
}
