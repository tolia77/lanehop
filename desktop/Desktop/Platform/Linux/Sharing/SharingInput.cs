using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Desktop.Platform.Linux.Helper;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Interfaces;
using Desktop.Services.Video;
using HelperProtocol;

namespace Desktop.Platform.Linux.Sharing;

/// <summary>
/// Mouse and keyboard through open sharing. Remembers what is held, to release it before sharing
/// ends and to refuse reserved combinations. Can be used on any thread.
/// </summary>
/// <param name="requireOpen">
/// Asked before everything but a release. Returns once input can be sent; throws when it cannot.
/// </param>
internal sealed class SharingInput(Action requireOpen, DesktopTypist typist, LogService log) : IKeyboardService, IMouseService
{
    /// <summary>The kernel's numbers of the left, right and middle button.</summary>
    private const ushort LeftButton = 0x110, RightButton = 0x111, MiddleButton = 0x112;

    private readonly object _sync = new();
    private readonly HashSet<ushort> _heldKeys = [], _heldButtons = [];
    private ISharedDesktop? _desktop;
    private PointerPlacement? _placement;
    private bool _isPaused;

    /// <summary>Starts using sharing that has opened.</summary>
    public void Attach(ISharedDesktop desktop)
    {
        lock (_sync)
        {
            _desktop = desktop;
            _isPaused = false;
            _placement = new PointerPlacement(() => PictureSize is { } size ? new MonitorArea(0, 0, size.Width, size.Height) : null);
        }
    }

    /// <summary>Releases everything that is held, and stops using the sharing.</summary>
    public void Detach()
    {
        lock (_sync)
        {
            ReleaseAll();
            _desktop = null;
            _placement = null;
        }
    }

    /// <summary>
    /// While another user is in front of the screen. Releases what is held, because the viewer's own
    /// release may never come.
    /// </summary>
    public bool IsPaused
    {
        set
        {
            lock (_sync)
            {
                if (value && !_isPaused) ReleaseAll();
                _isPaused = value;
            }
        }
    }

    private void ReleaseAll()
    {
        foreach (ushort key in _heldKeys) TryRelease(desktop => desktop.Key(key, pressed: false));
        foreach (ushort button in _heldButtons) TryRelease(desktop => desktop.Button(button, pressed: false));
        _heldKeys.Clear();
        _heldButtons.Clear();
    }

    private void TryRelease(Action<ISharedDesktop> release)
    {
        if (_desktop is not { Failed: false, Ended: false } desktop) return;
        try
        {
            release(desktop);
        }
        catch (DisplayUnavailableException)
        {
            // The others may still work, and the desktop releases everything when the sharing ends.
        }
    }

    /// <summary>Positions refer to it. The monitor's own size can be smaller, when the desktop is scaled.</summary>
    private PictureSize? PictureSize => _desktop?.Pictures.Size ?? _desktop?.Size;

    // Keyboard

    public void KeyDown(ushort vk)
    {
        if (!TryMap(vk, out ushort key)) return;
        Send(desktop =>
        {
            if (_heldKeys.Contains(key)) return;
            if (ReservedKeys.Contains(_heldKeys.Append(key).ToHashSet()))
                throw new InvalidOperationException("This key combination is reserved for the device itself.");
            Press(desktop, _heldKeys, key, () => desktop.Key(key, pressed: true));
        });
    }

    public void KeyUp(ushort vk)
    {
        if (!TryMap(vk, out ushort key)) return;
        lock (_sync)
            if (_heldKeys.Remove(key)) _desktop?.Key(key, pressed: false);
    }

    public void Press(ushort vk, int holdMs = 30)
    {
        KeyDown(vk);
        if (holdMs > 0) Thread.Sleep(holdMs);
        KeyUp(vk);
    }

    public void TypeText(string text)
    {
        requireOpen();
        typist.Type(text, requireOpen, TapShift);
    }

    /// <summary>
    /// Not while the viewer holds a key: that has the same effect already, and together they could be
    /// a shortcut.
    /// </summary>
    private void TapShift() => Send(desktop =>
    {
        const ushort Shift = VkToLinuxKeyMap.Shift;
        if (_heldKeys.Count > 0) return;
        Press(desktop, _heldKeys, Shift, () => desktop.Key(Shift, pressed: true));
        _heldKeys.Remove(Shift);
        desktop.Key(Shift, pressed: false);
    });

    private bool TryMap(ushort vk, out ushort key)
    {
        if (VkToLinuxKeyMap.TryGetLinuxKey(vk, out key)) return true;
        // Which key it was would be typed text.
        log.Warning("Screen sharing: a key without a mapping was ignored");
        return false;
    }

    // Mouse

    public void MoveTo(int x, int y, PictureSize? picture) =>
        Send(desktop => Place(desktop, _placement!.Move(x, y, picture ?? PictureSize)));

    public void MouseDown(int button)
    {
        ushort code = MapButton(button);
        Send(desktop =>
        {
            FollowMonitor(desktop);
            if (!_heldButtons.Contains(code))
                Press(desktop, _heldButtons, code, () => desktop.Button(code, pressed: true));
        });
    }

    public void MouseUp(int button)
    {
        ushort code = MapButton(button);
        lock (_sync)
            if (_heldButtons.Remove(code)) _desktop?.Button(code, pressed: false);
    }

    public void Scroll(int clicks)
    {
        if (clicks == 0) return;
        Send(desktop =>
        {
            FollowMonitor(desktop);
            desktop.Wheel(Math.Clamp(clicks, -InputEvent.MaxClicks, InputEvent.MaxClicks));
        });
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

    /// <summary>The same as on X11: anything unknown is the left button.</summary>
    private static ushort MapButton(int button) => button switch
    {
        1 => RightButton,
        2 => MiddleButton,
        _ => LeftButton,
    };

    /// <summary>
    /// Puts the pointer back on the point the viewer sees when the picture changed its size. Refuses the
    /// click before the size is known: the move to its place was refused as well.
    /// </summary>
    private void FollowMonitor(ISharedDesktop desktop)
    {
        if (PictureSize == null)
            throw new DisplayUnavailableException(
                UnavailableReason.NoPicture, "There is no picture yet that a position could refer to.");
        if (_placement!.Refresh() is { } moved) Place(desktop, moved);
    }

    /// <summary>From the middle of a pixel of the picture to the unit of the desktop.</summary>
    private void Place(ISharedDesktop desktop, (int X, int Y) position)
    {
        var picture = PictureSize!;
        var monitor = desktop.Size ?? picture;
        desktop.Move(
            (position.X + 0.5) * monitor.Width / picture.Width, (position.Y + 0.5) * monitor.Height / picture.Height);
    }

    private void Send(Action<ISharedDesktop> send)
    {
        requireOpen();
        lock (_sync)
        {
            if (_isPaused)
                throw new DisplayUnavailableException(UnavailableReason.NoPicture, "Another user is in front of the screen.");
            send(_desktop ?? throw new DisplayUnavailableException(
                UnavailableReason.Error, "Mouse and keyboard control has just ended on this device."));
        }
    }

    /// <summary>
    /// Counts it as held from the start: when the answer is missing, it may be down. After a clear
    /// refusal it is not.
    /// </summary>
    private static void Press(ISharedDesktop desktop, HashSet<ushort> held, ushort code, Action press)
    {
        held.Add(code);
        try
        {
            press();
        }
        catch
        {
            if (!desktop.Failed) held.Remove(code);
            throw;
        }
    }
}
