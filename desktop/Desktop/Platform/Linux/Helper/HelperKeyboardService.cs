using System.Threading;
using Desktop.Services;
using Desktop.Services.Interfaces;
using HelperProtocol;

namespace Desktop.Platform.Linux.Helper;

/// <summary>
/// Keys through the root helper's virtual keyboard, where the device's layout decides the
/// characters. Text goes to the desktop instead and never reaches the helper.
/// </summary>
internal sealed class HelperKeyboardService(HelperInput input, DesktopTypist typist, LogService log) : IKeyboardService
{
    public void KeyDown(ushort vk) => Send(vk, pressed: true);

    public void KeyUp(ushort vk) => Send(vk, pressed: false);

    public void Press(ushort vk, int holdMs = 30)
    {
        KeyDown(vk);
        if (holdMs > 0) Thread.Sleep(holdMs);
        KeyUp(vk);
    }

    public void TypeText(string text)
    {
        input.RequireAvailable();
        typist.Type(text, input.RequireAvailable, () => input.Tap(VkToLinuxKeyMap.Shift));
    }

    private void Send(ushort vk, bool pressed)
    {
        // Which key it was would be typed text.
        if (VkToLinuxKeyMap.TryGetLinuxKey(vk, out ushort key)) input.Send(InputEvent.Key(key, pressed));
        else log.Warning("HelperKeyboardService: a key without a mapping was ignored");
    }
}
