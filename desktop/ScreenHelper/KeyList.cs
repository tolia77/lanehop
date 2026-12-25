namespace ScreenHelper;

/// <summary>The only keys the virtual keyboard has, by the kernel's numbers.</summary>
internal static class KeyList
{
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

    private static IEnumerable<ushort> Range(int first, int last) =>
        Enumerable.Range(first, last - first + 1).Select(key => (ushort)key);
}
