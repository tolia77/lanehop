using Desktop.Services.Video;

namespace Desktop.Services.Interfaces;

/// <summary>
/// Mouse input abstraction for platform-specific implementations.
/// </summary>
public interface IMouseService
{
    /// <summary>Moves the pointer to a position within the picture of the primary monitor.</summary>
    /// <param name="picture">
    /// Size of the picture the position refers to, or null when no picture was sent yet: the position
    /// is then in pixels of the monitor itself.
    /// </param>
    void MoveTo(int x, int y, PictureSize? picture);
    void MouseDown(int button);
    void MouseUp(int button);
    void Scroll(int clicks);
    void Click(int button = 0, int delayMs = 30);
    void DoubleClick(int delayMs = 120);
}
