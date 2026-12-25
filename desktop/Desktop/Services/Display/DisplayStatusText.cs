namespace Desktop.Services.Display;

/// <summary>Explains an unavailable screen or input to the person at this device.</summary>
public static class DisplayStatusText
{
    /// <summary>
    /// The notice to show, or null when both parts work. When both are unavailable, one notice
    /// covers them, with the screen's reason. A missing picture gets no notice for either: whoever
    /// reads this text sees the screen.
    /// </summary>
    public static (string Title, string Reason)? Describe(CapabilityStatus screen, CapabilityStatus input)
    {
        if (!screen.IsAvailable && screen.Reason != UnavailableReason.NoPicture)
            return (
                input.IsAvailable
                    ? "This screen can't be viewed remotely"
                    : "This screen can't be viewed or controlled remotely",
                Explain(screen.Reason));
        if (!input.IsAvailable && input.Reason != UnavailableReason.NoPicture)
            return ("Remote mouse and keyboard don't work", Explain(input.Reason));
        return null;
    }

    private static string Explain(UnavailableReason reason) => reason switch
    {
        UnavailableReason.UnsupportedSession =>
            "This kind of desktop session is not supported yet.",
        UnavailableReason.HelperMissing =>
            "This desktop session needs the lanehop-helper package. It is not installed or not running.",
        UnavailableReason.GpuUnsupported =>
            "The picture can't be read on this graphics card, or its graphics libraries are missing.",
        UnavailableReason.PermissionRequired =>
            "Screen sharing and remote control have to be allowed on this computer once. "
            + "With the lanehop-helper package installed, no permission is needed.",
        UnavailableReason.NoDisplay => "No display was found on this computer.",
        _ => "Something went wrong while starting it. The logs have the details.",
    };
}
