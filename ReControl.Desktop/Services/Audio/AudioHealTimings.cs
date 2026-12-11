namespace ReControl.Desktop.Services.Audio;

/// <summary>
/// Knobs for <see cref="AudioStreamController"/>'s stall self-heal and telemetry tick
/// (Phase 48, R48-03 / contracts/audio-reliability.md). A record so tests can shrink them;
/// <see cref="TickMs"/> &lt;= 0 disables the real timer (tests drive ticks by hand).
/// </summary>
internal sealed record AudioHealTimings(
    int StallMs = 2000,
    int TickMs = 500,
    int MaxRestarts = 3,
    int BudgetWindowMs = 60_000)
{
    public static AudioHealTimings Default { get; } = new();
}
