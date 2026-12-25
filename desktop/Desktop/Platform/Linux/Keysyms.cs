using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Desktop.Platform.Linux;

/// <summary>X11 numbers of characters. Wayland desktops use the same ones.</summary>
internal static class Keysyms
{
    public const uint Enter = 0xFF0D, Tab = 0xFF09;

    /// <summary>
    /// The X11 number of each character. Of the control characters only line ends and tabs have a
    /// key; "\r\n" is one line end.
    /// </summary>
    public static List<uint> FromText(string text)
    {
        var keysyms = new List<uint>(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\n') keysyms.Add(Enter);
            else if (c == '\t') keysyms.Add(Tab);
            else if (char.IsSurrogatePair(text, i)) keysyms.Add(ToKeysym(char.ConvertToUtf32(text, i++)));
            else if (char.IsControl(c) || char.IsSurrogate(c)) continue;
            else keysyms.Add(ToKeysym(c));
        }
        return keysyms;
    }

    /// <summary>
    /// Many letters, such as Cyrillic ones, have an older number too, and layouts use that one. KWin
    /// compares numbers, so with the newer one it would not find the letter in the active layout.
    /// </summary>
    private static uint ToKeysym(int character)
    {
        if (character < 0x100) return (uint)character;
        try
        {
            if (xkb_utf32_to_keysym((uint)character) is var keysym and not 0) return keysym;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // The newer number still types the character.
        }
        return 0x01000000 + (uint)character;
    }

    [DllImport("libxkbcommon.so.0")] private static extern uint xkb_utf32_to_keysym(uint character);
}
