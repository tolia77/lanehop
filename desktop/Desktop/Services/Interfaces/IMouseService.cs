namespace Desktop.Services.Interfaces;

/// <summary>
/// Mouse input abstraction for platform-specific implementations.
/// </summary>
public interface IMouseService
{
    void MoveTo(int x, int y);
    void MouseDown(int button);
    void MouseUp(int button);
    void Scroll(int clicks);
    void Click(int button = 0, int delayMs = 30);
    void DoubleClick(int delayMs = 120);
}
