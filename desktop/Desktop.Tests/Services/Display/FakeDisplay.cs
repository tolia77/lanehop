using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Interfaces;
using Desktop.Services.Video;
using Desktop.Tests.Commands.Fakes;

namespace Desktop.Tests.Services.Display;

internal sealed class FakeScreen : IScreenCaptureService
{
    public bool Disposed { get; private set; }
    public ScreenCaptureResult Capture(ScreenFrame? recycled) => ScreenCaptureResult.Unchanged;
    public void Dispose() => Disposed = true;
}

internal sealed class FakePower : IDisplayPower
{
    private volatile bool _asleep;
    private int _reads;

    public bool IsAsleep
    {
        get { Interlocked.Increment(ref _reads); return _asleep; }
        set => _asleep = value;
    }

    public int Reads => _reads;
    public bool Disposed { get; private set; }
    public void Dispose() => Disposed = true;
}

internal sealed class DisposableKeyboard : IKeyboardService, IDisposable
{
    public bool Disposed { get; private set; }
    public void KeyDown(ushort vk) { }
    public void KeyUp(ushort vk) { }
    public void Press(ushort vk, int holdMs = 30) { }
    public void TypeText(string text) { }
    public void Dispose() => Disposed = true;
}

/// <summary>Backend whose statuses the test changes while it is in use.</summary>
internal sealed class ChangingDisplay : IDisplayBackend
{
    public string Name => "changing";
    public CapabilityStatus ScreenStatus { get; private set; } = CapabilityStatus.Available;
    public CapabilityStatus InputStatus { get; private set; } = CapabilityStatus.Available;
    public IScreenCaptureService? Screen => null;
    public IKeyboardService Keyboard { get; } = new FakeKeyboardService();
    public IMouseService Mouse { get; } = new FakeMouseService();
    public event Action? StatusChanged;
    public bool CanRequestPermission { get; init; }
    public int PermissionRequests { get; private set; }
    public void RequestPermission() => PermissionRequests++;
    public int Listeners => StatusChanged?.GetInvocationList().Length ?? 0;

    public void Change(CapabilityStatus? screen = null, CapabilityStatus? input = null)
    {
        ScreenStatus = screen ?? ScreenStatus;
        InputStatus = input ?? InputStatus;
        StatusChanged?.Invoke();
    }

    public void Dispose() { }
}

/// <summary>Candidate whose answers are scripted; counts how often it was opened.</summary>
internal sealed class FakeProvider(
    string name, CapabilityStatus session, Func<LogService, IDisplayBackend>? open = null) : IDisplayBackendProvider
{
    public int OpenCalls { get; private set; }
    public string Name => name;
    public CapabilityStatus CheckSession() => session;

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
