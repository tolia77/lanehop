namespace Desktop.Services.Display;

/// <summary>Why a part of the display backend is unavailable. <see cref="None"/> when it is available.</summary>
public enum DisplayUnavailableReason
{
    None,
    UnsupportedSession,
    NoDisplay,
    Error,
}

/// <summary>
/// Whether one part of a display backend (screen, or keyboard and mouse) works. Screen and input
/// have separate statuses because either can work alone.
/// </summary>
public readonly record struct DisplayPartStatus
{
    private DisplayPartStatus(bool isAvailable, DisplayUnavailableReason reason)
    {
        IsAvailable = isAvailable;
        Reason = reason;
    }

    public bool IsAvailable { get; }

    public DisplayUnavailableReason Reason { get; }

    public static DisplayPartStatus Available { get; } = new(true, DisplayUnavailableReason.None);

    public static DisplayPartStatus Unavailable(DisplayUnavailableReason reason) =>
        new(false, reason == DisplayUnavailableReason.None ? DisplayUnavailableReason.Error : reason);

    /// <summary>Wire value of <see cref="Reason"/>, or null when available.</summary>
    public string? WireReason => IsAvailable ? null : Reason switch
    {
        DisplayUnavailableReason.UnsupportedSession => "unsupported_session",
        DisplayUnavailableReason.NoDisplay => "no_display",
        _ => "error",
    };

    public override string ToString() => IsAvailable ? "available" : $"unavailable ({WireReason})";
}
