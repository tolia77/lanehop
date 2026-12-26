using System;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Interfaces;
using Desktop.Services.Video;

namespace Desktop.Platform.Linux.Sharing;

/// <summary>Times in milliseconds. A test seam; the defaults are for production.</summary>
/// <param name="Idle">Sharing ends when nobody took a picture or sent input for this long.</param>
/// <param name="Dialog">When opening takes longer than this, the desktop is asking the person.</param>
/// <param name="Retry">Pause before sharing is opened again by itself.</param>
/// <param name="Search">Pause before looking again whether the desktop offers sharing.</param>
/// <param name="Farewell">
/// When sharing stops working, how long to wait for the desktop to say that the person ended it.
/// </param>
/// <param name="InputWait">How long input waits for sharing to open.</param>
internal sealed record SharingTimes(
    int Idle = 5000, int Dialog = 3000, int Retry = 2000, int Search = 5000, int Farewell = 1000, int InputWait = 2000);

/// <summary>
/// Screen, mouse and keyboard through the desktop's own screen sharing. A person at the device allows
/// it once. Sharing is open only while a viewer is there: one who takes pictures or sends input. Until
/// then a stored permission counts as available.
/// </summary>
internal sealed class SharingDisplay : IScreenCaptureService
{
    private const int StepMs = 100;

    /// <summary>A viewer takes pictures many times a second.</summary>
    private const int ViewerMs = 1000;

    private readonly ISharingPortal _portal;
    private readonly SharingPermissionStore _store;
    private readonly Func<IDisplayPower> _openPower;
    private readonly Func<bool> _isUserInFront;
    private readonly SharingTimes _times;
    private readonly LogService _log;
    private readonly SharingInput _input;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly Task _loop;
    private readonly RetryThrottle _retrying, _searching;

    // Written by the loop only.
    private volatile Open? _open;
    private volatile SharingPermission? _permission;
    private volatile bool _isOffered, _isRefused, _isAsking, _hasProblem, _isInFront = true, _isLocked;
    private Task<SharingAnswer>? _opening;
    private CancellationTokenSource? _openingCancel;
    private long _openingSinceMs;
    private long? _failedSinceMs, _endedSinceMs;
    private string? _lastProblem;
    private (CapabilityStatus, CapabilityStatus) _reported;

    // Written by others.
    private volatile bool _isWanted, _isRequested;
    private volatile Card _card;
    private long _viewerMs = long.MinValue / 2;
    private bool _disposed;

    /// <summary>Sharing that is open, with what watches its pictures.</summary>
    private sealed record Open(ISharedDesktop Desktop, WatchedScreen Screen);

    public SharingDisplay(
        ISharingPortal portal, SharingPermissionStore store, DesktopTypist typist, LogService log,
        Func<IDisplayPower>? openPower = null, Func<bool>? isUserInFront = null, SharingTimes? times = null)
    {
        _portal = portal;
        _store = store;
        _log = log;
        _openPower = openPower ?? (() => new KernelDisplayPower());
        _isUserInFront = isUserInFront ?? SeatState.IsUserInFront;
        _times = times ?? new SharingTimes();
        _retrying = new RetryThrottle(_times.Retry);
        _searching = new RetryThrottle(_times.Search);
        _input = new SharingInput(RequireOpen, typist, log);
        _permission = store.Load();
        _reported = (ScreenStatus, InputStatus);
        _loop = Task.Run(RunAsync);
    }

    /// <summary>
    /// Whether to use sharing. While it is false, nothing is asked of the desktop, and open sharing ends.
    /// </summary>
    public bool IsWanted
    {
        get => _isWanted;
        set
        {
            if (_isWanted == value) return;
            _isWanted = value;
            Wake();
        }
    }

    /// <summary>Whether this desktop can share at all. Known only after it was wanted.</summary>
    public bool IsOffered => _isOffered;

    public bool IsOpen => _open != null;

    /// <summary>
    /// Whether a person allowed only the picture although the helper was there, also before the last
    /// start of the app. The helper must not overrule that until it has shown that it can read the card:
    /// then it is the way that needs no permission. Whoever installs it afterwards allows its control.
    /// </summary>
    public bool IsControlRefused => _permission is { Control: false, InsteadOfHelper: true };

    /// <summary>What the helper last showed about the graphics card; null when there is no helper.</summary>
    public bool? CardIsReadable
    {
        set => _card = value switch { null => Card.Unknown, true => Card.Readable, false => Card.Unreadable };
    }

    private enum Card { Unknown, Readable, Unreadable }

    public CapabilityStatus ScreenStatus => _open is { } open ? open.Screen.Status : ClosedStatus;

    public CapabilityStatus InputStatus
    {
        get
        {
            var status = CapabilityStatus.Available;
            if (_open is { } open)
            {
                if (!_isInFront) return CapabilityStatus.Unavailable(UnavailableReason.NoPicture);
                if (open.Desktop.ControlAllowed) return status;
            }
            else
            {
                status = ClosedStatus;
                if (!status.IsAvailable || _permission is { Control: true }) return status;
            }
            return CapabilityStatus.Unavailable(UnavailableReason.PermissionRequired);
        }
    }

    private CapabilityStatus ClosedStatus =>
        _isRefused || _isAsking || _permission == null ? CapabilityStatus.Unavailable(UnavailableReason.PermissionRequired)
        : _isLocked ? CapabilityStatus.Unavailable(UnavailableReason.NoPicture)
        : _hasProblem ? CapabilityStatus.Unavailable(UnavailableReason.Error)
        : CapabilityStatus.Available;

    /// <summary>Raised after a status, <see cref="IsOffered"/> or <see cref="IsOpen"/> changed, on any thread.</summary>
    public event Action? Changed;

    public IKeyboardService Keyboard => _input;
    public IMouseService Mouse => _input;

    /// <summary>Asks the person at the device, also after they refused. Returns at once.</summary>
    public void RequestPermission()
    {
        _isRequested = true;
        Wake();
    }

    public ScreenCaptureResult Capture(ScreenFrame? recycled = null)
    {
        NoticeViewer();
        return _open is { } open ? open.Screen.Capture(recycled) : ScreenCaptureResult.Lost;
    }

    private void NoticeViewer()
    {
        Interlocked.Exchange(ref _viewerMs, Environment.TickCount64);
        if (_open == null) Wake();
    }

    private long MsSinceViewer => Environment.TickCount64 - Interlocked.Read(ref _viewerMs);

    /// <summary>For input: opens sharing with the stored permission if needed, and waits for that.</summary>
    private void RequireOpen()
    {
        // First: after a failure, sharing opens again only for a viewer. Input that is refused is none.
        if (_open is { } used ? used.Desktop.ControlAllowed : _permission is { Control: true }) NoticeViewer();
        RequireInput();
        if (_open != null) return;
        long since = Environment.TickCount64;
        while (_open == null && Environment.TickCount64 - since < _times.InputWait)
        {
            Thread.Sleep(10);
            RequireInput();
        }
        if (_open == null) throw Unavailable(UnavailableReason.Error);
        RequireInput();
    }

    private void RequireInput()
    {
        if (InputStatus is { IsAvailable: false } status) throw Unavailable(status.Reason);
    }

    private static DisplayUnavailableException Unavailable(UnavailableReason reason) => new(
        reason,
        $"Mouse and keyboard control is unavailable on this device: {CapabilityStatus.Unavailable(reason).WireReason}");

    // The loop. It is the only one that opens and ends sharing, so there is never more than one dialog.

    private void Wake()
    {
        try { if (_wake.CurrentCount == 0) _wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    private async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await StepAsync();
            }
            catch (Exception ex)
            {
                Problem($"an unexpected {ex.GetType().Name}");
            }
            Report();
            await _wake.WaitAsync(StepMs);
        }
        await CancelOpeningAsync();
        await ForgetIfEndedAsync();
        await CloseAsync();
    }

    private async Task StepAsync()
    {
        if (_card == Card.Readable && IsControlRefused)
        {
            _permission = _permission! with { InsteadOfHelper = false };
            _store.Save(_permission);
        }
        if (!_isWanted)
        {
            _isRequested = false;
            await CancelOpeningAsync();
            await ForgetIfEndedAsync();
            await CloseAsync();
            return;
        }
        if (!_isOffered)
        {
            if (!_searching.TryBegin()) return;
            string? missing = await _portal.FindProblemAsync();
            if (missing != null)
            {
                Problem(missing);
                return;
            }
            _isOffered = true;
        }

        _isInFront = _isUserInFront();
        _input.IsPaused = !_isInFront;
        if (_opening is { } opening)
        {
            _isRequested = false; // that question is being asked already
            await FollowOpeningAsync(opening);
        }
        if (_open is { } open) await FollowOpenAsync(open);
        if (_opening != null) return;
        if (_isLocked && _retrying.TryBegin()) _isLocked = await _portal.EndsWhileLockedAsync();
        if (_isLocked) return;

        if (_isRequested)
        {
            _isRequested = false;
            // Without a missing permission there is nothing to ask for.
            if (ScreenStatus.Reason != UnavailableReason.PermissionRequired
                && InputStatus.Reason != UnavailableReason.PermissionRequired) return;
            await CloseAsync();
            // The stored permission would answer by itself, without what is missing.
            BeginOpening(null);
        }
        else if (_open == null && !_isRefused && MsSinceViewer < Math.Min(ViewerMs, _times.Idle) && _retrying.TryBegin())
        {
            // The desktop would refuse, and that must not count as the answer of a person.
            _isLocked = await _portal.EndsWhileLockedAsync();
            if (!_isLocked) BeginOpening(_permission?.Token);
        }
    }

    private void BeginOpening(string? token)
    {
        _openingCancel = new CancellationTokenSource();
        _openingSinceMs = Environment.TickCount64;
        _isAsking = token == null;
        _opening = _portal.OpenAsync(token, _openingCancel.Token);
    }

    private async Task FollowOpeningAsync(Task<SharingAnswer> opening)
    {
        if (!opening.IsCompleted)
        {
            // It asks after all, so the stored permission no longer counts.
            if (Environment.TickCount64 - _openingSinceMs > _times.Dialog) _isAsking = true;
            return;
        }

        _opening = null;
        _openingCancel!.Dispose();
        _openingCancel = null;
        SharingAnswer answer;
        try
        {
            answer = await opening;
        }
        catch (Exception ex)
        {
            _hasProblem = true;
            _isAsking = false;
            Problem($"it cannot be started ({ex.GetType().Name})");
            return;
        }

        if (!answer.Allowed && !answer.Refused && !_isAsking)
        {
            // Nobody was asked, so the stored permission may well be enough the next time.
            _hasProblem = true;
            Problem("the desktop did not start it");
            return;
        }
        TakeAnswer(answer);
        if (answer.Desktop is not { } desktop) return;

        _log.Info($"Screen sharing: started, control allowed: {desktop.ControlAllowed}, permission kept: {_permission != null}");
        _isInFront = _isUserInFront();
        // After a failure only a picture proves that it works again.
        var screen = new WatchedScreen(
            new SharingScreen(desktop, () => _isInFront), _openPower(), _log,
            unavailableUntilSeen: _hasProblem ? UnavailableReason.Error : UnavailableReason.None);
        screen.StatusChanged += Report;
        _input.Attach(desktop);
        _input.IsPaused = !_isInFront;
        _failedSinceMs = _endedSinceMs = null;
        _lastProblem = null;
        _open = new Open(desktop, screen);
        _isRefused = _isAsking = _hasProblem = false;
    }

    /// <summary>Keeps what the person decided, whether or not sharing has started.</summary>
    private void TakeAnswer(SharingAnswer answer)
    {
        if (!answer.Allowed)
        {
            _log.Info($"Screen sharing: {(answer.Refused ? "refused at the device" : "the question was not answered")}");
            Refuse(forget: answer.Refused);
            return;
        }

        var permission = answer.Token == null ? null : new SharingPermission(
            answer.Token, answer.ControlAllowed, InsteadOfHelper: _card == Card.Unreadable);
        if (permission != _permission) _store.Save(permission);
        _permission = permission;
        if (answer.Problem == null) return;
        _hasProblem = true;
        // Without a permission to try again with, the next attempt would ask again.
        _isRefused = permission == null;
        _isAsking = false;
        Problem($"it was allowed, but cannot be started ({answer.Problem})");
    }

    private async Task FollowOpenAsync(Open open)
    {
        long now = Environment.TickCount64;
        if (open.Desktop.Ended)
        {
            _endedSinceMs ??= now;
            if (await _portal.EndsWhileLockedAsync())
            {
                // Nobody took the permission back. Sharing opens again once the screen is unlocked.
                _log.Info("Screen sharing: ended, because the device was locked");
                _isLocked = true;
            }
            // The desktop can say a moment later that it is locked.
            else if (now - _endedSinceMs < _times.Farewell) return;
            else
            {
                _log.Info("Screen sharing: ended at the device");
                Refuse(forget: true);
            }
            await CloseAsync();
        }
        else if (open.Desktop.Failed)
        {
            _failedSinceMs ??= now;
            if (now - _failedSinceMs < _times.Farewell) return;
            Problem("it stopped working");
            _hasProblem = true;
            await CloseAsync();
        }
        else if (MsSinceViewer > _times.Idle)
        {
            await CloseAsync();
        }
    }

    /// <summary>For sharing that is closed before it was clear why the desktop had ended it.</summary>
    private async Task ForgetIfEndedAsync()
    {
        if (_open is { Desktop.Ended: true } && !await _portal.EndsWhileLockedAsync()) Refuse(forget: true);
    }

    /// <summary>From now on only <see cref="RequestPermission"/> or a restart of the app asks again.</summary>
    /// <param name="forget">Whether the person took back what they allowed before.</param>
    private void Refuse(bool forget)
    {
        _isRefused = true;
        _isAsking = false;
        if (!forget) return;
        if (_permission != null) _store.Save(null);
        _permission = null;
    }

    private async Task CloseAsync()
    {
        if (_open is not { } open) return;
        // First, because a key that stays down harms the user most.
        _input.Detach();
        _open = null;
        open.Screen.StatusChanged -= Report;
        open.Screen.Dispose();
        await open.Desktop.DisposeAsync();
        _log.Info("Screen sharing: stopped");
    }

    /// <summary>Closes the dialog, if there is one.</summary>
    private async Task CancelOpeningAsync()
    {
        if (_opening is not { } opening) return;
        _opening = null;
        _openingCancel!.Cancel();
        try
        {
            // It may have succeeded just before.
            var answer = await opening;
            if (answer.Allowed || answer.Refused) TakeAnswer(answer);
            if (answer.Desktop is { } desktop) await desktop.DisposeAsync();
        }
        catch (Exception)
        {
            // It was given up on purpose.
        }
        _isAsking = false;
        _openingCancel.Dispose();
        _openingCancel = null;
    }

    /// <summary>Tried again and again, so the same problem is written once.</summary>
    private void Problem(string text)
    {
        if (text != _lastProblem) _log.Warning($"Screen sharing: {text}");
        _lastProblem = text;
    }

    private bool _reportedOffered, _reportedOpen;
    private readonly object _reportSync = new();

    private void Report()
    {
        lock (_reportSync)
        {
            var now = (ScreenStatus, InputStatus);
            if (now == _reported && _reportedOffered == IsOffered && _reportedOpen == IsOpen) return;
            (_reported, _reportedOffered, _reportedOpen) = (now, IsOffered, IsOpen);
        }
        Changed?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stop.Cancel();
        Wake();
        // Every step of the loop has a limit.
        _loop.Wait(TimeSpan.FromSeconds(3));
    }
}
