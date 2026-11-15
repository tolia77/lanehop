namespace ReControl.Desktop.Platform.Linux.Audio;

/// <summary>Timing knobs for <see cref="LinuxAudioCaptureService"/>; tests shrink them.</summary>
/// <param name="StartBudgetMs">Total bound on <c>Start()</c> (R46-05).</param>
/// <param name="PactlInfoTimeoutMs">Bound on one <c>pactl info</c> probe.</param>
/// <param name="DebounceMs">Default-sink recheck debounce after a subscribe event (R46-07).</param>
/// <param name="RecoveryIntervalMs">Re-probe period after a mid-session loss (R46-08).</param>
/// <param name="MinRestartSpacingMs">Minimum gap between immediate recorder restarts.</param>
/// <param name="WatchdogTickMs">Silence watchdog timer period.</param>
internal sealed record LinuxAudioTimings(
    int StartBudgetMs = 3000,
    int PactlInfoTimeoutMs = 1500,
    int DebounceMs = 500,
    int RecoveryIntervalMs = 5000,
    int MinRestartSpacingMs = 2000,
    int WatchdogTickMs = 10)
{
    public static LinuxAudioTimings Default { get; } = new();
}
