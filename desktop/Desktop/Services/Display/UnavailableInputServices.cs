using Desktop.Services.Interfaces;

namespace Desktop.Services.Display;

/// <summary>Refuses every key press, so the sender gets an error instead of silence.</summary>
internal sealed class UnavailableKeyboardService(DisplayPartStatus status) : IKeyboardService
{
    public bool IsXtestAvailable => false;

    public void KeyDown(ushort vk) => throw Refusal();
    public void KeyUp(ushort vk) => throw Refusal();
    public void Press(ushort vk, int holdMs = 30) => throw Refusal();
    public void TypeText(string text) => throw Refusal();

    private DisplayUnavailableException Refusal() =>
        new(status.Reason, $"Keyboard control is unavailable on this device: {status.WireReason}");
}

/// <summary>Refuses every mouse action, so the sender gets an error instead of silence.</summary>
internal sealed class UnavailableMouseService(DisplayPartStatus status) : IMouseService
{
    public void MoveTo(int x, int y) => throw Refusal();
    public void MouseDown(int button) => throw Refusal();
    public void MouseUp(int button) => throw Refusal();
    public void Scroll(int clicks) => throw Refusal();
    public void Click(int button = 0, int delayMs = 30) => throw Refusal();
    public void DoubleClick(int delayMs = 120) => throw Refusal();

    private DisplayUnavailableException Refusal() =>
        new(status.Reason, $"Mouse control is unavailable on this device: {status.WireReason}");
}
