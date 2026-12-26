using System;
using System.Collections.Generic;
using System.Threading;
using Desktop.Platform.Linux.Helper;
using Desktop.Platform.Linux.Sharing;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Interfaces;
using Desktop.Services.Video;

namespace Desktop.Platform.Linux;

/// <summary>
/// Uses the helper wherever it works. While it is missing, or cannot read the graphics card, the
/// desktop's own screen sharing takes over, for picture and input together: a person who allowed only
/// the picture there must not be overruled through the helper.
/// </summary>
internal sealed class HelperOrSharingBackend : IDisplayBackend
{
    private const int StepMs = 250;

    private readonly IDisplayBackend _helper;
    private readonly SharingDisplay _sharing;
    private readonly InputGate _gate;
    private readonly LogService _log;
    private readonly int _patienceMs;
    private readonly SwitchingScreen _screen;
    private readonly SwitchingInput _input;
    private readonly Timer _timer;
    private readonly object _sync = new(), _reportSync = new();
    private (CapabilityStatus, CapabilityStatus) _reported;
    private long? _helperlessSinceMs, _helperBackSinceMs;
    private bool _cardIsUnreadable;
    private volatile bool _useSharing;
    private bool _disposed;

    /// <param name="helper">Taken over, like <paramref name="sharing"/>.</param>
    /// <param name="gate">The one that the helper asks while it types.</param>
    /// <param name="patienceMs">
    /// How long the helper may be away, as during its restart, and how long its input may take to follow
    /// its picture.
    /// </param>
    public HelperOrSharingBackend(
        IDisplayBackend helper, SharingDisplay sharing, InputGate gate, LogService log, int patienceMs = 2000)
    {
        _helper = helper;
        _sharing = sharing;
        _gate = gate;
        _log = log;
        _patienceMs = patienceMs;
        _screen = new SwitchingScreen(helper.Screen!, sharing, () => _useSharing);
        _input = new SwitchingInput(helper, sharing, gate);
        gate.IsClosed = sharing.IsControlRefused;
        _reported = (ScreenStatus, InputStatus);
        _helper.StatusChanged += Follow;
        _sharing.Changed += Follow;
        _timer = new Timer(_ => Follow(), null, 0, StepMs);
    }

    public string Name => "helper or sharing";
    public CapabilityStatus ScreenStatus => _useSharing ? _sharing.ScreenStatus : _helper.ScreenStatus;
    public CapabilityStatus InputStatus => _useSharing ? _sharing.InputStatus
        : _gate.IsClosed && _helper.InputStatus.IsAvailable ? CapabilityStatus.Unavailable(UnavailableReason.PermissionRequired)
        : _helper.InputStatus;
    public bool MayRecover => true;
    public bool CanRequestPermission => _useSharing;
    public event Action? StatusChanged;

    public IScreenCaptureService Screen => _screen;
    public IKeyboardService Keyboard => _input;
    public IMouseService Mouse => _input;

    public void RequestPermission()
    {
        if (_useSharing) _sharing.RequestPermission();
    }

    private void Follow()
    {
        try
        {
            Choose();
            Report();
        }
        catch (Exception ex)
        {
            _log.Error("Display backend: choosing between helper and sharing failed", ex);
        }
    }

    private void Choose()
    {
        // Switching can wait for an input event. Meanwhile the next step of the timer is not needed.
        if (!Monitor.TryEnter(_sync)) return;
        try
        {
            if (_disposed) return;
            bool wanted = IsSharingWanted();
            bool use = wanted && _sharing.IsOffered;
            // Before the switch, so that a text which is being typed stops.
            _gate.IsClosed = use || _sharing.IsControlRefused;
            if (use != _useSharing)
            {
                _log.Info($"Display backend: using {(use ? "the desktop's screen sharing" : "the helper")}");
                _input.Switch(use);
                _useSharing = use;
            }
            // Afterwards, because sharing ends with it.
            _sharing.IsWanted = wanted;
        }
        finally
        {
            Monitor.Exit(_sync);
        }
    }

    /// <summary>
    /// Only a helper that is missing or cannot read the graphics card is replaced. Any other answer,
    /// such as a sleeping monitor or another user in front, is the answer. Open sharing gives way only
    /// to a helper that really has a picture, and so does sharing that replaces an unreadable card: that
    /// helper has working input, which must not overrule a refusal as soon as the monitor sleeps.
    /// </summary>
    private bool IsSharingWanted()
    {
        long now = Environment.TickCount64;
        var status = _helper.ScreenStatus;
        bool helpless = status.Reason is UnavailableReason.HelperMissing or UnavailableReason.GpuUnsupported;
        if (!helpless) _helperlessSinceMs = null;
        else _helperlessSinceMs ??= now;
        if (status.Reason == UnavailableReason.GpuUnsupported) _cardIsUnreadable = true;
        else if (status.IsAvailable || status.Reason == UnavailableReason.HelperMissing) _cardIsUnreadable = false;
        if (status.IsAvailable) _sharing.CardIsReadable = true;
        else if (_cardIsUnreadable) _sharing.CardIsReadable = false;
        else if (status.Reason == UnavailableReason.HelperMissing) _sharing.CardIsReadable = null;
        if (!status.IsAvailable) _helperBackSinceMs = null;
        else _helperBackSinceMs ??= now;

        if (!_sharing.IsWanted) return helpless && now - _helperlessSinceMs >= _patienceMs;
        return status.IsAvailable
            ? !_helper.InputStatus.IsAvailable && now - _helperBackSinceMs < _patienceMs
            : helpless || _cardIsUnreadable || _sharing.IsOpen;
    }

    /// <summary>Not under the lock of the choice: a listener may wait for a thread that is sending input.</summary>
    private void Report()
    {
        lock (_reportSync)
        {
            var now = (ScreenStatus, InputStatus);
            if (now == _reported) return;
            _reported = now;
        }
        StatusChanged?.Invoke();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _timer.Dispose();
        _helper.StatusChanged -= Follow;
        _sharing.Changed -= Follow;
        _sharing.Dispose();
        _helper.Dispose();
    }

    /// <summary>Stays the same object while the source of the pictures changes.</summary>
    private sealed class SwitchingScreen(
        IScreenCaptureService helper, IScreenCaptureService sharing, Func<bool> useSharing) : IScreenCaptureService
    {
        /// <summary>After so many new pictures the caller has none of the other source left.</summary>
        private const int CallerKeeps = 2;

        private readonly object _sync = new();
        private bool _lastUsedSharing;
        private int _ownPictures = CallerKeeps;

        public ScreenCaptureResult Capture(ScreenFrame? recycled = null)
        {
            lock (_sync)
            {
                bool use = useSharing();
                if (use != _lastUsedSharing) _ownPictures = 0;
                _lastUsedSharing = use;
                // The other source may still compare with a picture it has made.
                var result = (use ? sharing : helper).Capture(_ownPictures < CallerKeeps ? null : recycled);
                if (result.Outcome == ScreenCaptureOutcome.New && _ownPictures < CallerKeeps) _ownPictures++;
                return result;
            }
        }

        /// <summary>The sources are not its own.</summary>
        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Mouse and keyboard that stay the same objects while their way to the system changes. Releases
    /// what is held on the old way, because the release from the viewer will take the new one.
    /// </summary>
    private sealed class SwitchingInput(
        IDisplayBackend helper, SharingDisplay sharing, InputGate gate) : IKeyboardService, IMouseService
    {
        private readonly object _sync = new();
        private readonly HashSet<ushort> _heldKeys = [];
        private readonly HashSet<int> _heldButtons = [];
        private volatile bool _useSharing;

        private IKeyboardService Keyboard => _useSharing ? sharing.Keyboard : helper.Keyboard;
        private IMouseService Mouse => _useSharing ? sharing.Mouse : helper.Mouse;

        public void Switch(bool useSharing)
        {
            lock (_sync)
            {
                foreach (ushort key in _heldKeys) TryRelease(() => Keyboard.KeyUp(key));
                foreach (int button in _heldButtons) TryRelease(() => Mouse.MouseUp(button));
                _heldKeys.Clear();
                _heldButtons.Clear();
                _useSharing = useSharing;
            }
        }

        /// <summary>Whatever cannot be reached any more has released its keys itself.</summary>
        private static void TryRelease(Action release)
        {
            try { release(); }
            catch (InvalidOperationException) { }
        }

        private void RequireAllowed()
        {
            if (!_useSharing) gate.Require();
        }

        public void KeyDown(ushort vk)
        {
            lock (_sync)
            {
                RequireAllowed();
                Keyboard.KeyDown(vk);
                _heldKeys.Add(vk);
            }
        }

        public void KeyUp(ushort vk)
        {
            lock (_sync)
            {
                _heldKeys.Remove(vk);
                Keyboard.KeyUp(vk);
            }
        }

        public void Press(ushort vk, int holdMs = 30)
        {
            KeyDown(vk);
            if (holdMs > 0) Thread.Sleep(holdMs);
            KeyUp(vk);
        }

        public void TypeText(string text)
        {
            RequireAllowed();
            Keyboard.TypeText(text);
        }

        public void MoveTo(int x, int y, PictureSize? picture)
        {
            RequireAllowed();
            Mouse.MoveTo(x, y, picture);
        }

        public void MouseDown(int button)
        {
            lock (_sync)
            {
                RequireAllowed();
                Mouse.MouseDown(button);
                _heldButtons.Add(button);
            }
        }

        public void MouseUp(int button)
        {
            lock (_sync)
            {
                _heldButtons.Remove(button);
                Mouse.MouseUp(button);
            }
        }

        public void Scroll(int clicks)
        {
            RequireAllowed();
            Mouse.Scroll(clicks);
        }

        public void Click(int button = 0, int delayMs = 30)
        {
            MouseDown(button);
            if (delayMs > 0) Thread.Sleep(delayMs);
            MouseUp(button);
        }

        public void DoubleClick(int delayMs = 120)
        {
            if (delayMs < 0) delayMs = 0;
            Click(0, delayMs / 2);
            if (delayMs > 0) Thread.Sleep(delayMs / 2);
            Click(0, delayMs / 2);
        }
    }
}
