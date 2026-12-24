using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Native;

namespace Desktop.Services.Clipboard.Platforms;

/// <summary>
/// The Windows clipboard, through a message-only window of its own. Not the app's main window:
/// there may be none, and it can be recreated.
///
/// The window belongs to a thread with its own message loop, and every read and write runs there.
/// Other threads only queue requests and post a message.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsClipboard : SystemClipboardBase
{
    private const string ClassName = "ClipboardWindow";
    private const uint RunRequestsMessage = Win32ClipboardInterop.WM_APP;
    private const uint CloseMessage = Win32ClipboardInterop.WM_APP + 1;

    // Another program may have the clipboard open; most let go within milliseconds.
    private const int OpenAttempts = 100;
    private const int OpenRetryDelayMs = 10;

    private Thread? _thread;
    private IntPtr _hwnd;

    public WindowsClipboard(LogService log) : base(log)
    {
    }

    protected override void OpenWatch()
    {
        var opened = new TaskCompletionSource();
        _thread = new Thread(() => Run(opened)) { IsBackground = true, Name = "WindowsClipboard" };
        _thread.Start();
        opened.Task.GetAwaiter().GetResult();
        Log.Info("clipboard: WindowsClipboard started");
    }

    protected override void WakeThread() =>
        Win32ClipboardInterop.PostMessage(_hwnd, RunRequestsMessage, IntPtr.Zero, IntPtr.Zero);

    protected override void CloseWatch()
    {
        if (_thread is not { } thread) return;

        // The thread releases everything itself: a window can be destroyed only by its own thread.
        if (_hwnd != IntPtr.Zero)
            Win32ClipboardInterop.PostMessage(_hwnd, CloseMessage, IntPtr.Zero, IntPtr.Zero);
        if (!thread.Join(2000)) Log.Warning("clipboard: the Windows clipboard thread did not end");
        _thread = null;
    }

    // Thread

    private void Run(TaskCompletionSource opened)
    {
        var instance = Win32ClipboardInterop.GetModuleHandle(null);
        // Referenced until the window is gone, or the GC would collect it.
        Win32ClipboardInterop.WndProcDelegate windowProc = OnMessage;
        ushort classAtom = 0;
        var hwnd = IntPtr.Zero;
        var closing = false;
        try
        {
            var windowClass = new Win32ClipboardInterop.WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<Win32ClipboardInterop.WNDCLASSEX>(),
                lpfnWndProc = windowProc,
                hInstance = instance,
                lpszClassName = ClassName,
            };
            classAtom = Win32ClipboardInterop.RegisterClassEx(ref windowClass);
            if (classAtom == 0) throw Failure("RegisterClassEx");

            hwnd = Win32ClipboardInterop.CreateWindowEx(
                dwExStyle: 0, lpClassName: ClassName, lpWindowName: null, dwStyle: 0,
                x: 0, y: 0, nWidth: 0, nHeight: 0,
                hWndParent: Win32ClipboardInterop.HWND_MESSAGE, hMenu: IntPtr.Zero, hInstance: instance,
                lpParam: IntPtr.Zero);
            if (hwnd == IntPtr.Zero) throw Failure("CreateWindowEx");
            if (!Win32ClipboardInterop.AddClipboardFormatListener(hwnd)) throw Failure("AddClipboardFormatListener");

            _hwnd = hwnd;
            opened.SetResult();

            int more;
            while ((more = Win32ClipboardInterop.GetMessage(out var message, IntPtr.Zero, 0, 0)) > 0)
                Win32ClipboardInterop.DispatchMessage(ref message);
            if (more < 0) throw Failure("GetMessage");
            closing = true;
        }
        catch (Exception ex)
        {
            // Before opening succeeded, the caller reports the failure; later nobody else does.
            if (!opened.TrySetException(ex) && !closing) ReportLost($"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _hwnd = IntPtr.Zero;
            if (hwnd != IntPtr.Zero)
            {
                Win32ClipboardInterop.RemoveClipboardFormatListener(hwnd);
                Win32ClipboardInterop.DestroyWindow(hwnd);
            }

            if (classAtom != 0) Win32ClipboardInterop.UnregisterClass(ClassName, instance);
            GC.KeepAlive(windowProc);
        }
    }

    // Reads the error code first: any other call may overwrite it.
    private static InvalidOperationException Failure(string function)
    {
        var error = Marshal.GetLastWin32Error();
        return new InvalidOperationException($"{function} failed errno={error}");
    }

    private IntPtr OnMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        // Windows calls this, so an exception must not leave it.
        try
        {
            switch (msg)
            {
                case Win32ClipboardInterop.WM_CLIPBOARDUPDATE:
                    // Our own write is no news.
                    if (Win32ClipboardInterop.GetClipboardOwner() != hwnd && Read(hwnd) is { } text)
                        RaiseClipboardChanged(text);
                    return IntPtr.Zero;
                case RunRequestsMessage:
                    RunRequests();
                    return IntPtr.Zero;
                case CloseMessage:
                    Win32ClipboardInterop.PostQuitMessage(0);
                    return IntPtr.Zero;
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"clipboard: {ex.GetType().Name}: {ex.Message}");
            return IntPtr.Zero;
        }

        return Win32ClipboardInterop.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    protected override void ReadText(TaskCompletionSource<string?> result) => result.TrySetResult(Read(_hwnd));

    protected override void WriteText(string text)
    {
        var memory = CopyToGlobalMemory(text);
        try
        {
            Open(_hwnd);
            try
            {
                if (!Win32ClipboardInterop.EmptyClipboard()) throw Failure("EmptyClipboard");
                if (Win32ClipboardInterop.SetClipboardData(Win32ClipboardInterop.CF_UNICODETEXT, memory) == IntPtr.Zero)
                    throw Failure("SetClipboardData");
                memory = IntPtr.Zero; // the clipboard owns it now
            }
            finally
            {
                Win32ClipboardInterop.CloseClipboard();
            }
        }
        finally
        {
            if (memory != IntPtr.Zero) Win32ClipboardInterop.GlobalFree(memory);
        }
    }

    private static IntPtr CopyToGlobalMemory(string text)
    {
        var bytes = ((nuint)text.Length + 1) * sizeof(char);
        var memory = Win32ClipboardInterop.GlobalAlloc(Win32ClipboardInterop.GMEM_MOVEABLE, bytes);
        if (memory == IntPtr.Zero) throw Failure("GlobalAlloc");

        var target = Win32ClipboardInterop.GlobalLock(memory);
        if (target == IntPtr.Zero)
        {
            Win32ClipboardInterop.GlobalFree(memory);
            throw new InvalidOperationException("GlobalLock failed");
        }

        Marshal.Copy(text.ToCharArray(), 0, target, text.Length);
        Marshal.WriteInt16(target, text.Length * sizeof(char), 0);
        Win32ClipboardInterop.GlobalUnlock(memory);
        return memory;
    }

    /// <summary>Null when the clipboard holds no text.</summary>
    private static string? Read(IntPtr hwnd)
    {
        Open(hwnd);
        try
        {
            var data = Win32ClipboardInterop.GetClipboardData(Win32ClipboardInterop.CF_UNICODETEXT);
            if (data == IntPtr.Zero) return null;

            var locked = Win32ClipboardInterop.GlobalLock(data);
            if (locked == IntPtr.Zero) return null;
            try { return Marshal.PtrToStringUni(locked); }
            finally { Win32ClipboardInterop.GlobalUnlock(data); }
        }
        finally
        {
            Win32ClipboardInterop.CloseClipboard();
        }
    }

    private static void Open(IntPtr hwnd)
    {
        for (var attempt = 1; !Win32ClipboardInterop.OpenClipboard(hwnd); attempt++)
        {
            if (attempt == OpenAttempts) throw Failure("OpenClipboard");
            Thread.Sleep(OpenRetryDelayMs);
            // A program that empties the clipboard waits for the previous owner, which may be us, to
            // handle a message. Peeking handles it; without that both would wait for each other.
            Win32ClipboardInterop.PeekMessage(out _, hwnd, 0, 0, Win32ClipboardInterop.PM_NOREMOVE);
        }
    }
}
