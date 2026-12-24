using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Native;
using Desktop.Platform.Linux;
using Desktop.Services.Display;

namespace Desktop.Services.Clipboard.Platforms;

/// <summary>
/// The CLIPBOARD selection of an X11 session, never PRIMARY.
///
/// X11 stores no clipboard contents: the program that copied last owns the selection and hands the
/// text to whoever asks. So this class reads by asking the owner, and after a write it is the owner
/// and answers others until somebody else copies. Text too large for one piece travels in parts, a
/// protocol called INCR, in both directions.
///
/// Everything runs on one thread with its own X11 connection. Other threads only queue requests and
/// wake it.
///
/// For X11 sessions only; Platform.ClipboardCatalog checks the session before choosing it.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class X11Clipboard : SystemClipboardBase
{
    // Longer texts are refused later anyway. Twice the limit, because the limit counts bytes after
    // line endings were shortened.
    private const int MaxReadBytes = 4_000_000;
    // One piece of a large text. Any X server accepts far more in one request.
    private const int MaxPieceBytes = 256 * 1024;
    // The clipboard manager keeps the text after this app exits. Larger texts are not handed over,
    // because the manager reads them in full at every copy.
    private const int MaxSavedChars = 32 * 1024;
    // How long the other program may take for its next step.
    private const long ReadStepTimeoutMs = 5_000;
    private const long SendStepTimeoutMs = 60_000;
    private const int TimeoutCheckMs = 500;

    private static readonly Encoding Latin1 = Encoding.Latin1;

    private IntPtr _display;
    private IntPtr _window;
    private int _xfixesEventBase;
    private int _pieceBytes;
    private int _wakeFd = -1;
    private Thread? _thread;
    private volatile bool _closing;

    private IntPtr _clipboard;
    private IntPtr _utf8String;
    private IntPtr _utf8Mime;
    private IntPtr _text;
    private IntPtr _targets;
    private IntPtr _multiple;
    private IntPtr _timestamp;
    private IntPtr _atomPair;
    private IntPtr _incr;
    private IntPtr _clipboardManager;
    private IntPtr _saveTargets;
    private IntPtr _saveProperty;
    // Taken in turn, so that a late answer to an abandoned read is not mistaken for the current one.
    private readonly IntPtr[] _readProperties = new IntPtr[4];
    private int _nextReadProperty;

    /// <summary>What we hand out while we own the selection.</summary>
    private string? _ownText;
    private IntPtr _ownedSince;

    private Reading? _reading;
    private readonly List<Sending> _sendings = [];

    private sealed class Reading
    {
        public required IntPtr Target;
        public required IntPtr Property;
        public required bool Announce;
        public required List<TaskCompletionSource<string?>> Waiting;
        /// <summary>The parts so far; null until the owner says that the text comes in parts.</summary>
        public MemoryStream? Parts;
        /// <summary>The rest is still taken, so that the owner is not left waiting, but not kept.</summary>
        public bool TooLarge;
        public long Deadline;
    }

    private sealed class Sending
    {
        public required IntPtr Window;
        public required IntPtr Property;
        public required IntPtr Type;
        public required byte[] Data;
        public int Sent;
        public long Deadline;
    }

    public X11Clipboard(LogService log) : base(log)
    {
    }

    protected override void OpenWatch()
    {
        _closing = false;
        X11Interop.XInitThreads(); // other classes use their own connections on other threads
        _display = X11Interop.XOpenDisplay(null);
        if (_display == IntPtr.Zero)
            throw new DisplayUnavailableException(UnavailableReason.NoDisplay, "Failed to open the X11 display.");
        X11ErrorGuard.Watch(_display); // a program that asked for the text may be gone when it is sent

        if (X11Interop.XFixesQueryExtension(_display, out _xfixesEventBase, out _) == 0)
            throw new InvalidOperationException("The X server has no XFixes extension.");
        if (X11Interop.XFixesQueryVersion(_display, out var major, out _) == 0 || major < 2)
            throw new InvalidOperationException($"XFixes version {major} is too old (need 2 or later).");

        _clipboard = Atom("CLIPBOARD");
        _utf8String = Atom("UTF8_STRING");
        _utf8Mime = Atom("text/plain;charset=utf-8");
        _text = Atom("TEXT");
        _targets = Atom("TARGETS");
        _multiple = Atom("MULTIPLE");
        _timestamp = Atom("TIMESTAMP");
        _atomPair = Atom("ATOM_PAIR");
        _incr = Atom("INCR");
        _clipboardManager = Atom("CLIPBOARD_MANAGER");
        _saveTargets = Atom("SAVE_TARGETS");
        _saveProperty = Atom("CLIPBOARD_SAVE");
        for (var i = 0; i < _readProperties.Length; i++) _readProperties[i] = Atom($"CLIPBOARD_READ_{i}");

        var maxRequest = X11Interop.XExtendedMaxRequestSize(_display).ToInt64();
        if (maxRequest == 0) maxRequest = X11Interop.XMaxRequestSize(_display).ToInt64();
        _pieceBytes = (int)Math.Min(MaxPieceBytes, maxRequest * 4 - 1024);

        var root = X11Interop.XRootWindow(_display, X11Interop.XDefaultScreen(_display));
        _window = X11Interop.XCreateSimpleWindow(
            _display, root, x: -10, y: -10, width: 1, height: 1, borderWidth: 0, border: 0, background: 0);
        X11Interop.XSelectInput(_display, _window, (IntPtr)X11Interop.PropertyChangeMask);
        X11Interop.XFixesSelectSelectionInput(
            _display, _window, _clipboard, X11Interop.XFixesSetSelectionOwnerNotifyMask);
        X11Interop.XFlush(_display);

        _wakeFd = X11Interop.eventfd(0, X11Interop.EFD_NONBLOCK | X11Interop.EFD_CLOEXEC);
        if (_wakeFd < 0) throw new InvalidOperationException($"eventfd failed errno={Marshal.GetLastWin32Error()}");

        _thread = new Thread(Run) { IsBackground = true, Name = "X11Clipboard" };
        _thread.Start();
        Log.Info("clipboard: X11Clipboard started");
    }

    private IntPtr Atom(string name) => X11Interop.XInternAtom(_display, name, false);

    protected override void WakeThread()
    {
        ulong one = 1;
        X11Interop.write(_wakeFd, ref one, sizeof(ulong));
    }

    protected override void CloseWatch()
    {
        _closing = true;
        if (_thread is { } thread)
        {
            WakeThread();
            if (!thread.Join(2000))
            {
                // It still uses the connection, so closing that would crash.
                Log.Warning("clipboard: the X11 thread did not end");
                _thread = null;
                _display = IntPtr.Zero;
                _wakeFd = -1;
                return;
            }

            _thread = null;
        }

        _ownText = null;
        _sendings.Clear();
        if (_wakeFd >= 0) X11Interop.close(_wakeFd);
        _wakeFd = -1;

        if (_display == IntPtr.Zero) return;
        if (_window != IntPtr.Zero) X11Interop.XDestroyWindow(_display, _window);
        _window = IntPtr.Zero;
        X11ErrorGuard.Unwatch(_display);
        X11Interop.XCloseDisplay(_display);
        _display = IntPtr.Zero;
    }

    // Thread

    private void Run()
    {
        try
        {
            var fds = new X11Interop.PollFd[2];
            fds[0] = new() { fd = X11Interop.XConnectionNumber(_display), events = X11Interop.POLLIN };
            fds[1] = new() { fd = _wakeFd, events = X11Interop.POLLIN };

            while (!_closing)
            {
                RunRequests();
                DropTimedOut();

                // Also sends whatever is still buffered. Checked last before waiting: a call above may
                // have moved events from the connection into the queue, which poll cannot see.
                if (X11Interop.XPending(_display) > 0)
                {
                    X11Interop.XNextEvent(_display, out var ev);
                    Handle(ref ev);
                    continue;
                }

                var waiting = _reading is not null || _sendings.Count > 0;
                X11Interop.poll(fds, (nuint)fds.Length, waiting ? TimeoutCheckMs : -1);
                ulong ignored = 0;
                X11Interop.read(_wakeFd, ref ignored, sizeof(ulong)); // resets it; does not block
            }
        }
        catch (Exception ex)
        {
            if (!_closing) ReportLost($"X11 thread threw {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            FinishReading(reading => reading.TrySetException(new InvalidOperationException("The clipboard was closed.")));
        }
    }

    private void Handle(ref X11Interop.XEvent ev)
    {
        if (ev.type == _xfixesEventBase) // XFixesSelectionNotify is event 0 of the extension
        {
            OnOwnerChanged(Unsafe.As<X11Interop.XEvent, X11Interop.XFixesSelectionNotifyEvent>(ref ev));
            return;
        }

        switch (ev.type)
        {
            case X11Interop.SelectionNotify:
                OnReadAnswered(Unsafe.As<X11Interop.XEvent, X11Interop.XSelectionEvent>(ref ev));
                break;
            case X11Interop.PropertyNotify:
                var property = Unsafe.As<X11Interop.XEvent, X11Interop.XPropertyEvent>(ref ev);
                if (property.state == X11Interop.PropertyDelete) SendNextPart(property.window, property.atom);
                else if (property.window == _window) ReadNextPart(property.atom);
                break;
            case X11Interop.SelectionRequest:
                Answer(Unsafe.As<X11Interop.XEvent, X11Interop.XSelectionRequestEvent>(ref ev));
                break;
            case X11Interop.SelectionClear:
                // We may own it again by the time this arrives.
                var clear = Unsafe.As<X11Interop.XEvent, X11Interop.XSelectionClearEvent>(ref ev);
                if (clear.selection == _clipboard && !IsOwner()) _ownText = null;
                break;
        }
    }

    private bool IsOwner() => X11Interop.XGetSelectionOwner(_display, _clipboard) == _window;

    private void DropTimedOut()
    {
        var now = Environment.TickCount64;
        if (_reading is { } reading && now > reading.Deadline)
        {
            Log.Warning("clipboard: the program that owns the text did not send it in time");
            FinishReading(waiting => waiting.TrySetException(new TimeoutException("The clipboard owner did not answer.")));
        }

        foreach (var sending in _sendings.Where(s => now > s.Deadline).ToList())
        {
            Log.Warning("clipboard: another program stopped reading a large text");
            EndSending(sending);
        }
    }

    // Reading

    private void OnOwnerChanged(X11Interop.XFixesSelectionNotifyEvent change)
    {
        if (change.selection != _clipboard) return;
        if (change.owner == _window)
        {
            _ownedSince = change.selection_timestamp;
            return;
        }

        // The owner quit and nobody took over: there is no text, and no answer to a running read.
        if (change.owner == IntPtr.Zero) FinishReading(waiting => waiting.TrySetResult(null));
        else StartReading(announce: true, waiting: []);
    }

    protected override void ReadText(TaskCompletionSource<string?> result)
    {
        if (_ownText is not null && IsOwner()) result.TrySetResult(_ownText);
        else if (_reading is { } current) current.Waiting.Add(result);
        else StartReading(announce: false, waiting: [result]);
    }

    /// <summary>
    /// Asks the owner for the text. Replaces a read that is still running: its text is outdated, so
    /// those who wait for it get the new one.
    /// </summary>
    private void StartReading(bool announce, List<TaskCompletionSource<string?>> waiting)
    {
        if (_reading is { } outdated) waiting.AddRange(outdated.Waiting);
        Request(_utf8String, announce, waiting);
    }

    private void Request(IntPtr target, bool announce, List<TaskCompletionSource<string?>> waiting)
    {
        var property = _readProperties[_nextReadProperty++ % _readProperties.Length];
        _reading = new Reading
        {
            Target = target,
            Property = property,
            Announce = announce,
            Waiting = waiting,
            Deadline = Environment.TickCount64 + ReadStepTimeoutMs,
        };
        X11Interop.XDeleteProperty(_display, _window, property);
        X11Interop.XConvertSelection(_display, _clipboard, target, property, _window, IntPtr.Zero /* CurrentTime */);
    }

    private void OnReadAnswered(X11Interop.XSelectionEvent answer)
    {
        if (_reading is not { Parts: null } reading) return;
        if (answer.selection != _clipboard || answer.target != reading.Target) return;

        if (answer.property == IntPtr.Zero)
        {
            // Old programs offer only Latin-1. Without that either, it is not text.
            if (reading.Target == _utf8String) Request(X11Interop.XA_STRING, reading.Announce, reading.Waiting);
            else Finish(null);
            return;
        }

        if (answer.property != reading.Property) return;
        var data = new MemoryStream();
        // Reading deletes the property, which asks the owner for the first part.
        var (type, _) = TakeProperty(reading, data);
        if (type == _incr)
        {
            reading.Parts = new MemoryStream();
            reading.Deadline = Environment.TickCount64 + ReadStepTimeoutMs;
            return;
        }

        Finish(Decode(reading, type, data));
    }

    private void ReadNextPart(IntPtr property)
    {
        if (_reading is not { Parts: { } parts } reading || property != reading.Property) return;

        var (type, count) = TakeProperty(reading, parts);
        if (type == IntPtr.Zero) return;
        reading.Deadline = Environment.TickCount64 + ReadStepTimeoutMs;
        // An empty part ends the text.
        if (count == 0) Finish(Decode(reading, type, parts));
    }

    /// <summary>
    /// Appends a property to <paramref name="data"/>, deletes it, and returns its type and size in
    /// bytes. The type is zero when there is no such property.
    /// </summary>
    private (IntPtr Type, long Count) TakeProperty(Reading reading, MemoryStream data)
    {
        const int longsPerCall = 256 * 1024; // the length is counted in 4-byte units
        long offset = 0;
        long total = 0;
        while (true)
        {
            // Deletes only once nothing is left, so the loop gets everything.
            var rc = X11Interop.XGetWindowProperty(
                _display, _window, reading.Property, new IntPtr(offset), new IntPtr(longsPerCall), delete: true,
                X11Interop.AnyPropertyType, out var type, out var format, out var items, out var left, out var value);
            if (rc != 0 || value == IntPtr.Zero) return (IntPtr.Zero, 0);
            try
            {
                if (format != 8) return (type, 0); // the size announced by INCR, or nothing we can use

                var count = (int)items.ToInt64();
                total += count;
                if (data.Length + count > MaxReadBytes) reading.TooLarge = true;
                if (!reading.TooLarge && count > 0)
                {
                    var bytes = new byte[count];
                    Marshal.Copy(value, bytes, 0, count);
                    data.Write(bytes);
                }

                if (left == IntPtr.Zero) return (type, total);
                offset += longsPerCall;
            }
            finally
            {
                X11Interop.XFree(value);
            }
        }
    }

    private string? Decode(Reading reading, IntPtr type, MemoryStream data)
    {
        if (type != _utf8String && type != X11Interop.XA_STRING) return null;
        if (reading.TooLarge)
        {
            Log.Warning($"clipboard: skipped a text of more than {MaxReadBytes} bytes");
            return null;
        }

        var encoding = type == _utf8String ? Encoding.UTF8 : Latin1;
        return encoding.GetString(data.GetBuffer(), 0, (int)data.Length);
    }

    private void Finish(string? text)
    {
        var announce = _reading!.Announce;
        FinishReading(waiting => waiting.TrySetResult(text));
        if (announce && !string.IsNullOrEmpty(text)) RaiseClipboardChanged(text);
    }

    private void FinishReading(Action<TaskCompletionSource<string?>> complete)
    {
        var reading = _reading;
        _reading = null;
        if (reading is null) return;
        foreach (var waiting in reading.Waiting) complete(waiting);
    }

    // Writing

    protected override void WriteText(string text)
    {
        X11ErrorGuard.Install();
        X11Interop.XSetSelectionOwner(_display, _clipboard, _window, IntPtr.Zero /* CurrentTime */);
        if (!IsOwner()) throw new InvalidOperationException("The X server did not make us the clipboard owner.");

        _ownText = text;
        // A read that is still running would bring the text from before.
        FinishReading(waiting => waiting.TrySetResult(text));
        SaveInClipboardManager(text);
    }

    /// <summary>Lets the desktop's clipboard manager, where there is one, keep the text after we exit.</summary>
    private void SaveInClipboardManager(string text)
    {
        if (text.Length > MaxSavedChars) return;
        if (X11Interop.XGetSelectionOwner(_display, _clipboardManager) == IntPtr.Zero) return;

        IntPtr[] targets = [_utf8String];
        X11Interop.XChangeProperty(
            _display, _window, _saveProperty, X11Interop.XA_ATOM, 32, X11Interop.PropModeReplace, targets, targets.Length);
        X11Interop.XConvertSelection(_display, _clipboardManager, _saveTargets, _saveProperty, _window, IntPtr.Zero);
    }

    private void Answer(X11Interop.XSelectionRequestEvent request)
    {
        X11ErrorGuard.Install(); // the window toolkit may have replaced it

        // Very old programs leave the property out and mean the target's name.
        var property = request.property == IntPtr.Zero ? request.target : request.property;
        var sent = request.selection == _clipboard && _ownText is { } text
            && Convert(text, request.requestor, request.target, property, nested: false);

        var ev = new X11Interop.XEvent();
        ref var answer = ref Unsafe.As<X11Interop.XEvent, X11Interop.XSelectionEvent>(ref ev);
        answer.type = X11Interop.SelectionNotify;
        answer.requestor = request.requestor;
        answer.selection = request.selection;
        answer.target = request.target;
        answer.property = sent ? property : IntPtr.Zero;
        answer.time = request.time;
        X11Interop.XSendEvent(_display, request.requestor, propagate: false, eventMask: 0, ref ev);
    }

    /// <summary>Puts the text, or what the target asks about it, into the other program's window.</summary>
    private bool Convert(string text, IntPtr window, IntPtr target, IntPtr property, bool nested)
    {
        if (target == _targets)
        {
            PutLongs(window, property, X11Interop.XA_ATOM,
                [_targets, _multiple, _timestamp, _utf8String, _utf8Mime, _text, X11Interop.XA_STRING]);
            return true;
        }

        if (target == _timestamp)
        {
            PutLongs(window, property, X11Interop.XA_INTEGER, [_ownedSince]);
            return true;
        }

        if (target == _multiple) return !nested && ConvertMultiple(text, window, property);

        if (target == _utf8String || target == _utf8Mime || target == _text)
        {
            Send(window, property, target == _text ? _utf8String : target, Encoding.UTF8.GetBytes(text));
            return true;
        }

        if (target == X11Interop.XA_STRING)
        {
            Send(window, property, target, Latin1.GetBytes(text));
            return true;
        }

        return false;
    }

    /// <summary>The property lists targets with the property for each; a refused one is cleared.</summary>
    private bool ConvertMultiple(string text, IntPtr window, IntPtr property)
    {
        const int maxLongs = 1024;
        var rc = X11Interop.XGetWindowProperty(
            _display, window, property, IntPtr.Zero, new IntPtr(maxLongs), delete: false, _atomPair,
            out _, out var format, out var items, out _, out var value);
        if (rc != 0 || value == IntPtr.Zero) return false;

        IntPtr[] pairs;
        try
        {
            if (format != 32) return false;
            pairs = new IntPtr[(int)items.ToInt64() / 2 * 2];
            Marshal.Copy(value, pairs, 0, pairs.Length);
        }
        finally
        {
            X11Interop.XFree(value);
        }

        for (var i = 0; i < pairs.Length; i += 2)
        {
            if (pairs[i + 1] == IntPtr.Zero || !Convert(text, window, pairs[i], pairs[i + 1], nested: true))
                pairs[i + 1] = IntPtr.Zero;
        }

        PutLongs(window, property, _atomPair, pairs);
        return true;
    }

    private void Send(IntPtr window, IntPtr property, IntPtr type, byte[] data)
    {
        // The same place asked again: what it was still getting is outdated.
        foreach (var old in _sendings.Where(s => s.Window == window && s.Property == property).ToList()) EndSending(old);

        if (data.Length <= _pieceBytes)
        {
            PutBytes(window, property, type, data);
            return;
        }

        // The other program deletes the property each time it is ready for the next part.
        X11Interop.XSelectInput(_display, window, (IntPtr)X11Interop.PropertyChangeMask);
        _sendings.Add(new Sending
        {
            Window = window,
            Property = property,
            Type = type,
            Data = data,
            Deadline = Environment.TickCount64 + SendStepTimeoutMs,
        });
        PutLongs(window, property, _incr, [data.Length]);
    }

    private void SendNextPart(IntPtr window, IntPtr property)
    {
        var sending = _sendings.Find(s => s.Window == window && s.Property == property);
        if (sending is null) return;

        // An empty part ends the text.
        var count = Math.Min(_pieceBytes, sending.Data.Length - sending.Sent);
        PutBytes(window, property, sending.Type, sending.Data.AsSpan(sending.Sent, count));
        sending.Sent += count;
        sending.Deadline = Environment.TickCount64 + SendStepTimeoutMs;
        if (count == 0) EndSending(sending);
    }

    private void EndSending(Sending sending)
    {
        _sendings.Remove(sending);
        if (_sendings.All(s => s.Window != sending.Window))
            X11Interop.XSelectInput(_display, sending.Window, IntPtr.Zero);
    }

    private void PutLongs(IntPtr window, IntPtr property, IntPtr type, IntPtr[] values) =>
        X11Interop.XChangeProperty(
            _display, window, property, type, 32, X11Interop.PropModeReplace, values, values.Length);

    private unsafe void PutBytes(IntPtr window, IntPtr property, IntPtr type, ReadOnlySpan<byte> data)
    {
        fixed (byte* start = data)
        {
            X11Interop.XChangeProperty(
                _display, window, property, type, 8, X11Interop.PropModeReplace, start, data.Length);
        }
    }
}
