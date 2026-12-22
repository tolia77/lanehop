namespace Desktop.Services.Interfaces;

/// <summary>
/// Keyboard input abstraction for platform-specific implementations.
/// </summary>
public interface IKeyboardService
{
    void KeyDown(ushort vk);
    void KeyUp(ushort vk);
    void Press(ushort vk, int holdMs = 30);

    /// <summary>
    /// Types a Unicode string verbatim (layout-independent).
    /// Used by keyboard.typeText (mobile soft keyboard, IME commits, non-Latin input).
    /// </summary>
    void TypeText(string text);
}
