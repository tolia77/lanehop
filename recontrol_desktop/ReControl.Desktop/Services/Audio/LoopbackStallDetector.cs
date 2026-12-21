using System.Threading;

namespace ReControl.Desktop.Services.Audio;

/// <summary>
/// Tells a frozen WASAPI loopback capture from a silent computer. Loopback delivers nothing during
/// silence, so missing data is a freeze only while the output meter keeps showing sound.
/// Pure: the caller supplies the clock and the meter reading.
/// </summary>
/// <remarks>
/// Restarts are limited until data arrives again, because some sound moves the meter but can never
/// be captured (exclusive-mode players). <see cref="NoteData"/> may be called from any thread.
/// </remarks>
internal sealed class LoopbackStallDetector
{
    public const int CheckIntervalMs = 500;
    public const int StallMs = 2000;
    public const int MaxRestarts = 3;

    /// <summary>About -80 dBFS; below this the output counts as silent.</summary>
    private const float AudiblePeak = 0.0001f;

    private int _dataSinceCheck;
    private long? _audibleSinceMs;
    private int _restarts;

    /// <summary>Records that real captured data arrived.</summary>
    public void NoteData() => Volatile.Write(ref _dataSinceCheck, 1);

    /// <summary>Call every <see cref="CheckIntervalMs"/>; true when the capture must be restarted.</summary>
    public bool Check(long nowMs, float outputPeak)
    {
        if (Interlocked.Exchange(ref _dataSinceCheck, 0) == 1)
        {
            _audibleSinceMs = null;
            _restarts = 0;
            return false;
        }

        // One silent reading clears it: the meter can lag behind the end of a sound.
        if (outputPeak < AudiblePeak)
        {
            _audibleSinceMs = null;
            return false;
        }

        _audibleSinceMs ??= nowMs;
        if (nowMs - _audibleSinceMs.Value < StallMs || _restarts >= MaxRestarts) return false;

        _restarts++;
        _audibleSinceMs = null;
        return true;
    }
}
