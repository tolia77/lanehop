using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using Desktop.Models;
using Desktop.Native;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Interfaces;

namespace Desktop.Platform.Linux;

/// <summary>
/// Linux keyboard input simulation via X11 XTEST extension.
/// Uses VK-to-keysym-to-keycode conversion pipeline.
/// Opens its own X11 display connection (X11 is not thread-safe).
/// </summary>
[SupportedOSPlatform("linux")]
internal class LinuxKeyboardService : IKeyboardService, IDisposable
{
    private readonly LogService _log;
    private readonly IntPtr _display;

    public LinuxKeyboardService(LogService log)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));

        _display = X11Interop.XOpenDisplay(null);
        if (_display == IntPtr.Zero)
            throw new DisplayUnavailableException(
                UnavailableReason.NoDisplay,
                "Failed to open X11 display for keyboard service. Ensure DISPLAY is set.");

        // Without a window nothing else handles X11 errors, and an unhandled one ends the process.
        X11ErrorGuard.Watch(_display);

        // Keyboard and mouse both go through XTEST, and without it X11 drops their events silently.
        if (!X11Interop.XTestQueryExtension(_display, out _, out _, out _, out _))
        {
            X11ErrorGuard.Unwatch(_display);
            X11Interop.XCloseDisplay(_display);
            throw new DisplayUnavailableException(
                UnavailableReason.Error, "The X server has no XTEST extension.");
        }
    }

    public void KeyDown(ushort vk)
    {
        if (!VkToKeysymMap.TryGetKeysym(vk, out var keysym))
        {
            _log.Warning("LinuxKeyboardService: a key without a mapping was ignored");
            return;
        }

        var keycode = X11Interop.XKeysymToKeycode(_display, keysym);
        if (keycode == 0)
        {
            _log.Warning("LinuxKeyboardService: the keyboard layout has no key for this input"); // which one would be typed text
            return;
        }

        X11Interop.XTestFakeKeyEvent(_display, keycode, true, 0);
        X11Interop.XFlush(_display);
    }

    public void KeyUp(ushort vk)
    {
        if (!VkToKeysymMap.TryGetKeysym(vk, out var keysym))
        {
            _log.Warning("LinuxKeyboardService: a key without a mapping was ignored");
            return;
        }

        var keycode = X11Interop.XKeysymToKeycode(_display, keysym);
        if (keycode == 0)
        {
            _log.Warning("LinuxKeyboardService: the keyboard layout has no key for this input"); // which one would be typed text
            return;
        }

        X11Interop.XTestFakeKeyEvent(_display, keycode, false, 0);
        X11Interop.XFlush(_display);
    }

    public void Press(ushort vk, int holdMs = 30)
    {
        KeyDown(vk);
        if (holdMs > 0) Thread.Sleep(holdMs);
        KeyUp(vk);
    }

    /// <summary>
    /// Layout-independent: gives each character to an unused key and presses that. The keys of the
    /// layout would miss other alphabets, and need Shift for some characters.
    /// </summary>
    public void TypeText(string text)
    {
        var keysyms = Keysyms.FromText(text);
        if (keysyms.Count == 0) return;

        // Searched each time: a change of the layout can use them.
        var keys = FindEmptyKeycodes(_display);
        if (keys.Count == 0)
            throw new DisplayUnavailableException(
                UnavailableReason.Error, "Text cannot be typed because the device's keyboard layout has no unused key.");
        bool capsLock = CapsLockIsOn();
        // It would make capital letters of small ones.
        if (capsLock) X11Interop.XkbLockModifiers(_display, X11Interop.XkbUseCoreKbd, X11Interop.LockMask, 0);
        try
        {
            TypeInGroups(keysyms, keys, Assign, Press, Thread.Sleep);
        }
        finally
        {
            if (capsLock)
            {
                X11Interop.XkbLockModifiers(
                    _display, X11Interop.XkbUseCoreKbd, X11Interop.LockMask, X11Interop.LockMask);
                X11Interop.XSync(_display, false);
            }
        }

        void Assign(int key, uint keysym) =>
            // For both shift levels, so that the press without Shift always gives the character.
            X11Interop.XChangeKeyboardMapping(_display, key, 2, [keysym, keysym], 1);

        void Press(IReadOnlyList<int> group)
        {
            X11Interop.XSync(_display, false);
            foreach (int key in group)
            {
                X11Interop.XTestFakeKeyEvent(_display, (uint)key, true, 0);
                X11Interop.XTestFakeKeyEvent(_display, (uint)key, false, 0);
            }
            X11Interop.XSync(_display, false);
        }
    }

    private bool CapsLockIsOn()
    {
        var root = X11Interop.XRootWindow(_display, X11Interop.XDefaultScreen(_display));
        X11Interop.XQueryPointer(_display, root, out _, out _, out _, out _, out _, out _, out uint state);
        return (state & X11Interop.LockMask) != 0;
    }

    /// <summary>
    /// An application asks for a key's meaning only when it handles the key. So every character of
    /// a group gets a key of its own, and the keys keep their meaning for a moment after the presses.
    /// </summary>
    /// <param name="assign">Gives a key a keysym; 0 takes its meaning away.</param>
    internal static void TypeInGroups(
        IReadOnlyList<uint> keysyms, IReadOnlyList<int> emptyKeys,
        Action<int, uint> assign, Action<IReadOnlyList<int>> press, Action<int> wait)
    {
        int size = Math.Min(emptyKeys.Count, X11SpareKeys.MaxKeys);
        var group = new List<int>(size);
        try
        {
            for (int done = 0; done < keysyms.Count; done += group.Count)
            {
                group.Clear();
                for (int i = 0; i < size && done + i < keysyms.Count; i++)
                {
                    assign(emptyKeys[i], keysyms[done + i]);
                    group.Add(emptyKeys[i]);
                }
                press(group);
                wait(X11SpareKeys.SettleMs);
            }
        }
        finally
        {
            for (int i = 0; i < Math.Min(size, keysyms.Count); i++) assign(emptyKeys[i], 0);
            press([]);
        }
    }

    /// <summary>All keycodes with no keysyms bound, highest first.</summary>
    internal static List<int> FindEmptyKeycodes(IntPtr display)
    {
        var found = new List<int>();
        X11Interop.XDisplayKeycodes(display, out int minKc, out int maxKc);
        IntPtr mapPtr = X11Interop.XGetKeyboardMapping(display, (byte)minKc, maxKc - minKc + 1, out int perKc);
        if (mapPtr == IntPtr.Zero) return found;

        try
        {
            for (int kc = maxKc; kc >= minKc; kc--)
            {
                bool empty = true;
                for (int s = 0; s < perKc; s++)
                {
                    long offset = ((long)(kc - minKc) * perKc + s) * IntPtr.Size;
                    if (Marshal.ReadIntPtr(mapPtr, (int)offset) != IntPtr.Zero)
                    {
                        empty = false;
                        break;
                    }
                }
                if (empty) found.Add(kc);
            }
        }
        finally
        {
            X11Interop.XFree(mapPtr);
        }

        return found;
    }

    public void Dispose()
    {
        if (_display != IntPtr.Zero)
        {
            X11ErrorGuard.Unwatch(_display);
            X11Interop.XCloseDisplay(_display);
        }
    }
}
