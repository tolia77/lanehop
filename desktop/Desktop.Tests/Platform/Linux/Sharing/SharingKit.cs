using Desktop.Platform.Linux.Sharing;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Interfaces;
using Desktop.Services.Video;
using Desktop.Tests.Commands.Fakes;

namespace Desktop.Tests.Platform.Linux.Sharing;

/// <summary>A desktop that asks a person. The test is the person.</summary>
internal sealed class FakePortal : ISharingPortal
{
    private readonly object _sync = new();
    private readonly List<string?> _tokens = [];
    private readonly List<FakeSharedDesktop> _sessions = [];
    private TaskCompletionSource<SharingAnswer>? _dialog;
    private int _searches;

    public volatile string? Missing;
    /// <summary>The token that is enough without a dialog.</summary>
    public volatile string? ValidToken;
    public volatile bool Broken;
    public volatile bool StartsWithoutPicture;
    /// <summary>Sharing is allowed, but does not start.</summary>
    public volatile bool BreaksOnceAllowed;
    /// <summary>Ends every attempt with a stored permission without a dialog and without a refusal.</summary>
    public volatile bool GivesUp;
    /// <summary>Holds back the answer to a stored permission, and gives it even when canceled.</summary>
    public volatile TaskCompletionSource? Delay;

    /// <summary>The screen is locked on a desktop that allows no sharing meanwhile.</summary>
    public volatile bool Locked;

    public int Searches => Volatile.Read(ref _searches);
    /// <summary>What sharing was opened with, one entry per attempt.</summary>
    public string?[] Attempts { get { lock (_sync) return [.. _tokens]; } }
    public FakeSharedDesktop[] Sessions { get { lock (_sync) return [.. _sessions]; } }
    public FakeSharedDesktop Current => Sessions[^1];
    public bool HasDialog { get { lock (_sync) return _dialog != null; } }
    public int Dialogs { get; private set; }

    public Task<string?> FindProblemAsync()
    {
        Interlocked.Increment(ref _searches);
        return Task.FromResult(Missing);
    }

    public Task<bool> EndsWhileLockedAsync() => Task.FromResult(Locked);

    public Task<SharingAnswer> OpenAsync(string? token, CancellationToken cancel)
    {
        lock (_sync)
        {
            _tokens.Add(token);
            if (Broken || Locked) return Task.FromException<SharingAnswer>(new TimeoutException());
            if (token != null && GivesUp) return Task.FromResult(new SharingAnswer(null));
            if (token != null && token == ValidToken)
            {
                var allowed = Allow(control: true);
                return Delay is { } delay ? delay.Task.ContinueWith(_ => allowed) : Task.FromResult(allowed);
            }
            var dialog = _dialog = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Dialogs++;
            cancel.Register(() =>
            {
                lock (_sync) if (_dialog == dialog) _dialog = null;
                dialog.TrySetCanceled();
            });
            return dialog.Task;
        }
    }

    public void AnswerAllow(bool control = true, bool remember = true)
    {
        lock (_sync) TakeDialog().SetResult(Allow(control, remember));
    }

    public void AnswerRefuse()
    {
        lock (_sync) TakeDialog().SetResult(new SharingAnswer(null, Refused: true));
    }

    /// <summary>The dialog goes away without an answer.</summary>
    public void EndDialog()
    {
        lock (_sync) TakeDialog().SetResult(new SharingAnswer(null));
    }

    private TaskCompletionSource<SharingAnswer> TakeDialog()
    {
        var dialog = _dialog ?? throw new InvalidOperationException("There is no dialog.");
        _dialog = null;
        return dialog;
    }

    private SharingAnswer Allow(bool control, bool remember = true)
    {
        ValidToken = remember ? $"secret-{_tokens.Count}" : null;
        if (BreaksOnceAllowed) return new SharingAnswer(null, ValidToken, ControlAllowed: control, Problem: "IOException");
        var session = new FakeSharedDesktop(control);
        if (!StartsWithoutPicture) session.Pictures.Show(7);
        _sessions.Add(session);
        return new SharingAnswer(session, ValidToken, ControlAllowed: control);
    }
}

internal sealed class FakeSharedDesktop(bool controlAllowed) : ISharedDesktop
{
    private readonly object _sync = new();
    private readonly List<string> _events = [];

    public FakeStream Pictures { get; } = new();
    IPictureStream ISharedDesktop.Pictures => Pictures;
    public bool ControlAllowed => controlAllowed;
    public volatile bool HasEnded, HasFailed;
    public bool Ended => HasEnded;
    public bool Failed => HasFailed;
    /// <summary>Half of the picture, as on a desktop scaled to 200 %.</summary>
    public PictureSize? Size { get; set; } = new(100, 50);

    /// <summary>What the desktop was told, ending with "closed".</summary>
    public string[] Events { get { lock (_sync) return [.. _events]; } }
    public bool Closed => Events.LastOrDefault() == "closed";

    public void Key(ushort code, bool pressed) => Add($"key {code} {(pressed ? "down" : "up")}");
    public void Button(ushort code, bool pressed) => Add($"button {code} {(pressed ? "down" : "up")}");
    public void Wheel(int clicks) => Add($"wheel {clicks}");
    public void Move(double x, double y) => Add(FormattableString.Invariant($"move {x} {y}"));

    public ValueTask DisposeAsync()
    {
        Add("closed");
        return ValueTask.CompletedTask;
    }

    private void Add(string text) { lock (_sync) _events.Add(text); }
}

internal sealed class FakeStream : IPictureStream
{
    private readonly object _sync = new();
    private ScreenFrame? _next;

    public bool Failed => false;
    public PictureSize? Size { get; set; } = new(200, 100);
    public bool HasStarted { get; private set; }

    public void Show(byte color, int width = 200, int height = 100)
    {
        var frame = new ScreenFrame(width, height, width * 4);
        Array.Fill(frame.Pixels, color);
        lock (_sync) (_next, Size, HasStarted) = (frame, new PictureSize(width, height), true);
    }

    public ScreenFrame? Take(ScreenFrame? recycled)
    {
        lock (_sync)
        {
            var frame = _next;
            _next = null;
            return frame;
        }
    }

    public void Dispose() { }
}

/// <summary>The helper as the rest of the backend sees it.</summary>
internal sealed class FakeHelper : IDisplayBackend, IScreenCaptureService
{
    public const byte Color = 100;

    private volatile object _screenStatus, _inputStatus;

    public FakeHelper(UnavailableReason screen, UnavailableReason input)
    {
        _screenStatus = ToStatus(screen);
        _inputStatus = ToStatus(input);
    }

    public string Name => "helper";
    public CapabilityStatus ScreenStatus => (CapabilityStatus)_screenStatus;
    public CapabilityStatus InputStatus => (CapabilityStatus)_inputStatus;
    public event Action? StatusChanged;
    public IScreenCaptureService Screen => this;
    public FakeKeyboardService Keys { get; } = new();
    public FakeMouseService Pointer { get; } = new();
    public IKeyboardService Keyboard => Keys;
    public IMouseService Mouse => Pointer;

    public void Become(UnavailableReason screen, UnavailableReason input)
    {
        _screenStatus = ToStatus(screen);
        _inputStatus = ToStatus(input);
        StatusChanged?.Invoke();
    }

    public ScreenCaptureResult Capture(ScreenFrame? recycled = null)
    {
        if (!ScreenStatus.IsAvailable) return ScreenCaptureResult.LostBecause(ScreenStatus.Reason);
        var frame = new ScreenFrame(200, 100, 800);
        Array.Fill(frame.Pixels, Color);
        return ScreenCaptureResult.New(frame);
    }

    public void Dispose() { }

    private static object ToStatus(UnavailableReason reason) =>
        reason == UnavailableReason.None ? CapabilityStatus.Available : CapabilityStatus.Unavailable(reason);
}
