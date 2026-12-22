namespace Desktop.Services.Display;

/// <summary>Explains an unavailable screen or input to the person at this device.</summary>
public static class DisplayStatusText
{
    /// <summary>
    /// The notice to show, or null when both parts work. When both are unavailable, one notice
    /// covers them, with the screen's reason.
    /// </summary>
    public static (string Title, string Reason)? Describe(DisplayPartStatus screen, DisplayPartStatus input)
    {
        if (!screen.IsAvailable)
            return (
                input.IsAvailable
                    ? "This screen can't be viewed remotely"
                    : "This screen can't be viewed or controlled remotely",
                Explain(screen.Reason));
        if (!input.IsAvailable)
            return ("Remote mouse and keyboard don't work", Explain(input.Reason));
        return null;
    }

    private static string Explain(DisplayUnavailableReason reason) => reason switch
    {
        DisplayUnavailableReason.UnsupportedSession =>
            "This computer is running a Wayland session, and Wayland is not supported yet.",
        DisplayUnavailableReason.NoDisplay => "No display was found on this computer.",
        _ => "Something went wrong while starting it. The logs have the details.",
    };
}
