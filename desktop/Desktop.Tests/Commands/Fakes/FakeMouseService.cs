using System.Collections.Generic;
using Desktop.Services.Interfaces;
using Desktop.Services.Video;

namespace Desktop.Tests.Commands.Fakes;

/// <summary>
/// Hand-rolled fake IMouseService that records every call.
/// No Moq — tests use hand-rolled fakes rather than a mocking dependency.
/// </summary>
public class FakeMouseService : IMouseService
{
    public List<(int x, int y, PictureSize? picture)> MoveToCalls { get; } = new();
    public List<int> MouseDownCalls { get; } = new();
    public List<int> MouseUpCalls { get; } = new();
    public List<int> ScrollCalls { get; } = new();
    public List<(int button, int delayMs)> ClickCalls { get; } = new();
    public List<int> DoubleClickCalls { get; } = new();

    public void MoveTo(int x, int y, PictureSize? picture) => MoveToCalls.Add((x, y, picture));

    public void MouseDown(int button) => MouseDownCalls.Add(button);

    public void MouseUp(int button) => MouseUpCalls.Add(button);

    public void Scroll(int clicks) => ScrollCalls.Add(clicks);

    public void Click(int button = 0, int delayMs = 30) => ClickCalls.Add((button, delayMs));

    public void DoubleClick(int delayMs = 120) => DoubleClickCalls.Add(delayMs);
}
