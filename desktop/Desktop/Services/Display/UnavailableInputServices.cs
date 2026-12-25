using Desktop.Services.Interfaces;
using Desktop.Services.Video;

namespace Desktop.Services.Display;

/// <summary>Refuses every key press, so the sender gets an error instead of silence.</summary>
/// <param name="status">Asked on every use, because the reason can change.</param>
internal sealed class UnavailableKeyboardService(Func<CapabilityStatus> status) : IKeyboardService
{
    public void KeyDown(ushort vk) => throw Refusal();
    public void KeyUp(ushort vk) => throw Refusal();
    public void Press(ushort vk, int holdMs = 30) => throw Refusal();
    public void TypeText(string text) => throw Refusal();

    private DisplayUnavailableException Refusal()
    {
        var now = status();
        return new(now.Reason, $"Keyboard control is unavailable on this device: {now.WireReason}");
    }
}

/// <summary>Refuses every mouse action, so the sender gets an error instead of silence.</summary>
/// <param name="status">Asked on every use, because the reason can change.</param>
internal sealed class UnavailableMouseService(Func<CapabilityStatus> status) : IMouseService
{
    public void MoveTo(int x, int y, PictureSize? picture) => throw Refusal();
    public void MouseDown(int button) => throw Refusal();
    public void MouseUp(int button) => throw Refusal();
    public void Scroll(int clicks) => throw Refusal();
    public void Click(int button = 0, int delayMs = 30) => throw Refusal();
    public void DoubleClick(int delayMs = 120) => throw Refusal();

    private DisplayUnavailableException Refusal()
    {
        var now = status();
        return new(now.Reason, $"Mouse control is unavailable on this device: {now.WireReason}");
    }
}
