namespace ScreenHelper;

/// <summary>The only keys the virtual keyboard has, by the kernel's numbers.</summary>
internal static class KeyList
{
    private const ushort LeftControl = 29, RightControl = 97, LeftAlt = 56, RightAlt = 100, PrintScreen = 99;

    public static readonly IReadOnlySet<ushort> All = new HashSet<ushort>(
    [
        .. Range(1, 83),    // Escape to keypad period: the main block, F1 to F10, the keypad
        87, 88,             // F11, F12
        .. Range(97, 100),  // right Control, keypad slash, PrintScreen, right Alt
        .. Range(102, 111), // Home to Delete
        119,                // Pause
        .. Range(125, 127), // both logo keys, menu
        .. Range(183, 194), // F13 to F24
    ]);

    /// <summary>
    /// Whether keys held together would control the kernel or switch to another login:
    /// Alt+PrintScreen, Ctrl+Alt+F1 to F12.
    /// </summary>
    public static bool IsReserved(IReadOnlySet<ushort> held)
    {
        bool alt = held.Contains(LeftAlt) || held.Contains(RightAlt);
        if (!alt) return false;
        if (held.Contains(PrintScreen)) return true;
        return (held.Contains(LeftControl) || held.Contains(RightControl)) && held.Any(IsF1ToF12);
    }

    private static bool IsF1ToF12(ushort key) => key is (>= 59 and <= 68) or 87 or 88;

    private static IEnumerable<ushort> Range(int first, int last) =>
        Enumerable.Range(first, last - first + 1).Select(key => (ushort)key);
}
