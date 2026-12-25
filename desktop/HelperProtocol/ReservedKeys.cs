namespace HelperProtocol;

/// <summary>Combinations that a remote viewer may not press, whichever way the keys reach the system.</summary>
public static class ReservedKeys
{
    private const ushort LeftControl = 29, RightControl = 97, LeftAlt = 56, RightAlt = 100, PrintScreen = 99;

    /// <summary>
    /// Whether keys held together would control the kernel or switch to another login:
    /// Alt+PrintScreen, Ctrl+Alt+F1 to F12. Takes the kernel's numbers of the keys.
    /// </summary>
    public static bool Contains(IReadOnlySet<ushort> held)
    {
        bool alt = held.Contains(LeftAlt) || held.Contains(RightAlt);
        if (!alt) return false;
        if (held.Contains(PrintScreen)) return true;
        return (held.Contains(LeftControl) || held.Contains(RightControl)) && held.Any(IsF1ToF12);
    }

    private static bool IsF1ToF12(ushort key) => key is (>= 59 and <= 68) or 87 or 88;
}
