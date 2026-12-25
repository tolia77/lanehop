using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Desktop.Services;
using Desktop.Services.Display;

namespace Desktop.Platform.Linux;

/// <summary>
/// Lets the desktop itself type text, whatever the active keyboard layout is. A virtual keyboard
/// cannot: it only presses keys, and the layout gives them their meaning. KWin has a request for
/// it from Plasma 6.5 on. Every text gets its own connection, so a restarted desktop needs no care.
/// X11 applications get the text through spare keys that the desktop presses.
/// </summary>
/// <param name="socketPath">The desktop's Wayland socket, or null when the session names none.</param>
internal sealed class DesktopTypist(string? socketPath, X11SpareKeys spareKeys)
{
    private const uint Enter = 0xFF0D, Tab = 0xFF09;

    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Returns once the desktop has typed everything.</summary>
    /// <param name="requireAvailable">Asked before every character; throws when typing has to stop.</param>
    /// <exception cref="DisplayUnavailableException">The text was not typed, or not all of it.</exception>
    public void Type(string text, Action requireAvailable)
    {
        var keysyms = ToKeysyms(text);
        if (keysyms.Count == 0) return;

        bool restoreCapsLock = false;
        try
        {
            using var keyboard = Open();
            if (keyboard.CapsLockIsOn)
            {
                // It would swap upper and lower case.
                restoreCapsLock = true;
                keyboard.PressCapsLock();
                if (keyboard.CapsLockIsOn)
                    throw new DisplayUnavailableException(
                        UnavailableReason.Error, "Text cannot be typed because Caps Lock on the device stays on.");
            }
            try
            {
                TypeAll(keysyms, keyboard, requireAvailable);
            }
            catch (DisplayUnavailableException)
            {
                if (restoreCapsLock) TryRestoreCapsLock(keyboard);
                throw;
            }
            // All of the text is there: an error now would make the sender type it twice.
            if (restoreCapsLock) TryRestoreCapsLock(keyboard);
        }
        catch (IOException)
        {
            if (restoreCapsLock) TryRestoreCapsLock();
            throw NotAnswering();
        }
        catch (TimeoutException)
        {
            throw NotAnswering();
        }
    }

    /// <summary>
    /// Looks which kind of application is in front once per group. That can change during a long
    /// text, and asking also keeps Xwayland from falling behind: it needs about 25 ms for each
    /// character that KWin types with a changed keymap, and would answer the next text too late.
    /// Enter and Tab end a group, because they can bring another window to the front.
    /// </summary>
    private void TypeAll(List<uint> keysyms, DesktopKeyboard keyboard, Action requireAvailable)
    {
        try
        {
            for (int done = 0; done < keysyms.Count;)
            {
                var group = keysyms.GetRange(done, Math.Min(X11SpareKeys.MaxKeys, keysyms.Count - done));
                int end = group.FindIndex(keysym => keysym is Enter or Tab) + 1;
                if (end > 0) group.RemoveRange(end, group.Count - end);
                var keys = spareKeys.Assign(group);
                int count = keys?.Count ?? group.Count;
                for (int i = 0; i < count; i++)
                {
                    requireAvailable();
                    if (keys == null) keyboard.Type(group[i]);
                    else keyboard.PressX11Key(keys[i]);
                }
                if (keys != null) Thread.Sleep(X11SpareKeys.SettleMs);
                done += count;
            }
        }
        finally
        {
            spareKeys.Clear();
        }
    }

    private DesktopKeyboard Open() => new(socketPath ?? throw new IOException("The session has no desktop socket."));

    /// <summary>Over a new connection when there is none, or when it is gone: the desktop may still be there.</summary>
    private void TryRestoreCapsLock(DesktopKeyboard? connected = null)
    {
        try
        {
            if (connected != null)
            {
                try
                {
                    RestoreCapsLock(connected);
                    return;
                }
                catch (IOException)
                {
                }
            }
            using var keyboard = Open();
            RestoreCapsLock(keyboard);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or DisplayUnavailableException)
        {
            // What happened to the text is what counts for the sender.
        }
    }

    private static void RestoreCapsLock(DesktopKeyboard keyboard)
    {
        if (!keyboard.CapsLockIsOn) keyboard.PressCapsLock();
    }

    private static DisplayUnavailableException NotAnswering() => new(
        UnavailableReason.Error, "The device's desktop does not answer, so the text was not typed completely.");

    /// <summary>
    /// The X11 number of each character. Of the control characters only line ends and tabs have a
    /// key; "\r\n" is one line end.
    /// </summary>
    private static List<uint> ToKeysyms(string text)
    {
        var keysyms = new List<uint>(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\n') keysyms.Add(Enter);
            else if (c == '\t') keysyms.Add(Tab);
            else if (char.IsSurrogatePair(text, i)) keysyms.Add(ToKeysym(char.ConvertToUtf32(text, i++)));
            else if (char.IsControl(c) || char.IsSurrogate(c)) continue;
            else keysyms.Add(ToKeysym(c));
        }
        return keysyms;
    }

    /// <summary>
    /// Many letters, such as Cyrillic ones, have an older number too, and layouts use that one. KWin
    /// compares numbers, so with the newer one it would not find the letter in the active layout.
    /// </summary>
    private static uint ToKeysym(int character)
    {
        if (character < 0x100) return (uint)character;
        try
        {
            if (xkb_utf32_to_keysym((uint)character) is var keysym and not 0) return keysym;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // KWin itself needs the library, so this is not a desktop that can type.
        }
        return 0x01000000 + (uint)character;
    }

    [DllImport("libxkbcommon.so.0")] private static extern uint xkb_utf32_to_keysym(uint character);

    /// <summary>One connection to KWin's interfaces for typing and for the state of Caps Lock.</summary>
    private sealed class DesktopKeyboard : IDisposable
    {
        private const string InputInterface = "org_kde_kwin_fake_input";
        private const uint InputVersion = 6;
        private const int Authenticate = 0, KeyboardKey = 10, KeyboardKeysym = 12;

        private const string StateInterface = "org_kde_kwin_keystate";
        private const int FetchStates = 0, StateChanged = 0;
        private const uint StateOfCapsLock = 0, Locked = 2;

        private const uint CapsLockKey = 58, ShiftKey = 42;

        private readonly WaylandConnection _connection;
        private readonly uint _input;
        private readonly uint? _states;

        /// <exception cref="DisplayUnavailableException">This desktop cannot type text.</exception>
        public DesktopKeyboard(string socketPath)
        {
            _connection = new WaylandConnection(socketPath, AnswerTimeout);
            try
            {
                _input = _connection.Bind(InputInterface, InputVersion) ?? throw new DisplayUnavailableException(
                    UnavailableReason.UnsupportedSession, "Typing text is not supported in this device's desktop session.");
                _states = _connection.Bind(StateInterface, 1);
                _connection.EventReceived += OnEvent;
                _connection.Request(
                    _input, Authenticate, WaylandConnection.Text("Lanehop"), WaylandConnection.Text("Remote control"));
                UpdateStates();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        /// <summary>False as well when the desktop does not tell.</summary>
        public bool CapsLockIsOn { get; private set; }

        public void Type(uint keysym)
        {
            Press(KeyboardKeysym, keysym);
            // Keeps the desktop's pace, and shows an error before the next character.
            _connection.RoundTrip();
        }

        public void PressX11Key(int keycode)
        {
            Press(KeyboardKey, (uint)(keycode - 8)); // X11 counts from 8
            _connection.RoundTrip();
        }

        /// <summary>
        /// Together with Shift: layout options can give the key alone another meaning, such as
        /// Escape or the next layout, and keep Caps Lock on Shift with it.
        /// </summary>
        public void PressCapsLock()
        {
            Send(KeyboardKey, ShiftKey, pressed: true);
            Press(KeyboardKey, CapsLockKey);
            Send(KeyboardKey, ShiftKey, pressed: false);
            UpdateStates();
        }

        private void Press(int request, uint key)
        {
            Send(request, key, pressed: true);
            Send(request, key, pressed: false);
        }

        private void Send(int request, uint key, bool pressed) => _connection.Request(
            _input, request, WaylandConnection.Word(key), WaylandConnection.Word(pressed ? 1u : 0));

        private void UpdateStates()
        {
            if (_states is { } states) _connection.Request(states, FetchStates);
            _connection.RoundTrip();
        }

        private void OnEvent(uint sender, int opcode, ReadOnlySpan<byte> arguments)
        {
            if (sender == _states && opcode == StateChanged
                && WaylandConnection.ReadWord(arguments, 0) == StateOfCapsLock)
                CapsLockIsOn = WaylandConnection.ReadWord(arguments, 1) == Locked;
        }

        public void Dispose() => _connection.Dispose();
    }
}
