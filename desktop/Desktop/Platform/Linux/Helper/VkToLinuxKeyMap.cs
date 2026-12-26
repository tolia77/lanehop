using System.Collections.Generic;

namespace Desktop.Platform.Linux.Helper;

/// <summary>
/// Windows virtual key codes to the kernel's key numbers (linux/input-event-codes.h). Covers the same
/// keys as <see cref="Desktop.Models.VkToKeysymMap"/>. A number stands for a place on the keyboard,
/// so the device's layout decides the character.
/// </summary>
internal static class VkToLinuxKeyMap
{
    /// <summary>The kernel's number of the left Shift key.</summary>
    public const ushort Shift = 42;

    private static readonly Dictionary<ushort, ushort> Map = Build();

    public static IReadOnlyCollection<ushort> LinuxKeys => Map.Values;

    /// <summary>False for a key that is not supported.</summary>
    public static bool TryGetLinuxKey(ushort vk, out ushort key) => Map.TryGetValue(vk, out key);

    private static Dictionary<ushort, ushort> Build()
    {
        var map = new Dictionary<ushort, ushort>
        {
            // Modifiers: without a side, sided
            { 0x10, Shift }, { 0xA0, Shift }, { 0xA1, 54 },   // Shift
            { 0x11, 29 }, { 0xA2, 29 }, { 0xA3, 97 },   // Control
            { 0x12, 56 }, { 0xA4, 56 }, { 0xA5, 100 },  // Alt
            { 0x5B, 125 }, { 0x5C, 126 },               // logo

            // Arrows and navigation
            { 0x25, 105 }, { 0x26, 103 }, { 0x27, 106 }, { 0x28, 108 }, // Left, Up, Right, Down
            { 0x24, 102 }, { 0x23, 107 }, // Home, End
            { 0x21, 104 }, { 0x22, 109 }, // Page Up, Page Down
            { 0x2D, 110 }, { 0x2E, 111 }, // Insert, Delete

            // Special keys
            { 0x1B, 1 }, { 0x0D, 28 }, { 0x09, 15 }, { 0x08, 14 }, { 0x20, 57 }, // Escape, Enter, Tab, Backspace, Space
            { 0x14, 58 }, { 0x90, 69 }, { 0x91, 70 },  // Caps Lock, Num Lock, Scroll Lock
            { 0x2C, 99 }, { 0x13, 119 }, { 0x5D, 127 }, // PrintScreen, Pause, menu

            // Keypad operators: * + - . /
            { 0x6A, 55 }, { 0x6B, 78 }, { 0x6D, 74 }, { 0x6E, 83 }, { 0x6F, 98 },

            // Punctuation, as printed on a US keyboard
            { 186, 39 }, { 187, 13 }, { 188, 51 }, { 189, 12 }, { 190, 52 }, { 191, 53 }, // ; = , - . /
            { 192, 41 }, { 219, 26 }, { 220, 43 }, { 221, 27 }, { 222, 40 },              // ` [ \ ] '
        };

        Row(map, "1234567890", 2);
        Row(map, "QWERTYUIOP", 16);
        Row(map, "ASDFGHJKL", 30);
        Row(map, "ZXCVBNM", 44);

        ushort[] keypad = [82, 79, 80, 81, 75, 76, 77, 71, 72, 73]; // 0 to 9
        for (int i = 0; i < keypad.Length; i++) map.Add((ushort)(0x60 + i), keypad[i]);

        for (int i = 0; i < 24; i++) // F1 to F10, F11 and F12, F13 to F24
            map.Add((ushort)(0x70 + i), (ushort)(i < 10 ? 59 + i : i < 12 ? 87 + i - 10 : 183 + i - 12));
        return map;
    }

    /// <summary>Neighbors on the keyboard have consecutive numbers. The letters and digits are their own codes.</summary>
    private static void Row(Dictionary<ushort, ushort> map, string keys, int first)
    {
        for (int i = 0; i < keys.Length; i++) map.Add(keys[i], (ushort)(first + i));
    }
}
