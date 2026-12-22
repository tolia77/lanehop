using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Interfaces;
using Desktop.Tests.Commands.Fakes;

namespace Desktop.Tests.Services.Display;

internal sealed class FakeScreen : IScreenCaptureService
{
    public int Width => 640;
    public int Height => 480;
    public bool Disposed { get; private set; }
    public bool CaptureFrame(byte[] buffer) => true;
    public void Dispose() => Disposed = true;
}

internal sealed class DisposableKeyboard(bool inputExtension = true) : IKeyboardService, IDisposable
{
    public bool Disposed { get; private set; }
    public bool IsXtestAvailable => inputExtension;
    public void KeyDown(ushort vk) { }
    public void KeyUp(ushort vk) { }
    public void Press(ushort vk, int holdMs = 30) { }
    public void TypeText(string text) { }
    public void Dispose() => Disposed = true;
}

/// <summary>Candidate whose answers are scripted; counts how often it was opened.</summary>
internal sealed class FakeProvider(
    string name, DisplayPartStatus session, Func<LogService, IDisplayBackend>? open = null) : IDisplayBackendProvider
{
    public int OpenCalls { get; private set; }
    public string Name => name;
    public DisplayPartStatus CheckSession() => session;

    public IDisplayBackend Open(LogService log)
    {
        OpenCalls++;
        return open != null
            ? open(log)
            : DisplayBackend.Open(name, log, () => new FakeScreen(), () => new FakeKeyboardService(), () => new FakeMouseService());
    }
}

/// <summary>Log written to a throwaway directory, readable through <see cref="LogService.Snapshot"/>.</summary>
internal static class TestLog
{
    public static LogService Create() =>
        new(logDirectory: Path.Combine(Path.GetTempPath(), "desktop-tests-" + Path.GetRandomFileName()));
}
