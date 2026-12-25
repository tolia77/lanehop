using System.Threading;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Interfaces;
using HelperProtocol;

namespace Desktop.Platform.Linux.Helper;

/// <summary>Keys through the root helper's virtual keyboard. The device's layout decides the characters.</summary>
internal sealed class HelperKeyboardService(HelperInput input, LogService log) : IKeyboardService
{
    public void KeyDown(ushort vk) => Send(vk, pressed: true);

    public void KeyUp(ushort vk) => Send(vk, pressed: false);

    public void Press(ushort vk, int holdMs = 30)
    {
        KeyDown(vk);
        if (holdMs > 0) Thread.Sleep(holdMs);
        KeyUp(vk);
    }

    public void TypeText(string text) => throw new DisplayUnavailableException(
        UnavailableReason.UnsupportedSession, "Typing text is not supported in this device's desktop session yet.");

    private void Send(ushort vk, bool pressed)
    {
        // Which key it was would be typed text.
        if (VkToLinuxKeyMap.TryGetLinuxKey(vk, out ushort key)) input.Send(InputEvent.Key(key, pressed));
        else log.Warning("HelperKeyboardService: a key without a mapping was ignored");
    }
}
