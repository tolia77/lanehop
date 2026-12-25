namespace Desktop.Services;

/// <summary>Why a capability is unavailable. <see cref="None"/> when it is available.</summary>
public enum UnavailableReason
{
    None,
    UnsupportedSession,
    NoDisplay,

    /// <summary>The monitor shows nothing now: asleep, switched off or removed. Usually temporary.</summary>
    NoPicture,

    /// <summary>A separate program that this session needs is not installed or not running.</summary>
    HelperMissing,

    /// <summary>The picture cannot be read on this graphics card, or its libraries are missing.</summary>
    GpuUnsupported,

    /// <summary>A person at the device has to allow it first.</summary>
    PermissionRequired,

    /// <summary>Withheld on purpose: nobody is signed in to the device yet.</summary>
    LoginScreen,
    Error,
}

/// <summary>Whether one capability of this device (screen, keyboard and mouse, or clipboard) works.</summary>
public readonly record struct CapabilityStatus
{
    private CapabilityStatus(bool isAvailable, UnavailableReason reason)
    {
        IsAvailable = isAvailable;
        Reason = reason;
    }

    public bool IsAvailable { get; }

    public UnavailableReason Reason { get; }

    public static CapabilityStatus Available { get; } = new(true, UnavailableReason.None);

    public static CapabilityStatus Unavailable(UnavailableReason reason) =>
        new(false, reason == UnavailableReason.None ? UnavailableReason.Error : reason);

    /// <summary>Wire value of <see cref="Reason"/>, or null when available.</summary>
    public string? WireReason => IsAvailable ? null : Reason switch
    {
        UnavailableReason.UnsupportedSession => "unsupported_session",
        UnavailableReason.NoDisplay => "no_display",
        UnavailableReason.NoPicture => "no_picture",
        UnavailableReason.HelperMissing => "helper_missing",
        UnavailableReason.GpuUnsupported => "gpu_unsupported",
        UnavailableReason.PermissionRequired => "permission_required",
        UnavailableReason.LoginScreen => "login_screen",
        _ => "error",
    };

    public override string ToString() => IsAvailable ? "available" : $"unavailable ({WireReason})";
}
