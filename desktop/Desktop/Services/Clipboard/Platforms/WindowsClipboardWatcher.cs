using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using Avalonia.Threading;
using Desktop.Native;

namespace Desktop.Services.Clipboard.Platforms;

/// <summary>
/// Win32 clipboard change watcher built on a dedicated HWND_MESSAGE window.
/// Uses a dedicated HWND (NOT Win32Properties.AddWndProcHookCallback) because Avalonia's
/// main HWND can be destroyed/recreated on theme/DPI changes, silently breaking
/// AddClipboardFormatListener.
///
/// Threading model:
///   - Start() dispatches HWND creation to Avalonia's UI thread, whose existing message
///     pump dispatches WM_CLIPBOARDUPDATE.
///   - WndProc immediately offloads the clipboard read to ThreadPool.QueueUserWorkItem
///     so the message pump is never blocked by the 5x10ms OpenClipboard retry loop.
///
/// The WndProc delegate is rooted via GCHandle.Alloc to prevent the GC from
/// collecting/moving the marshalled function pointer.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsClipboardWatcher : ClipboardWatcherBase
{
    private const string ClassName = "ClipboardWatcherWindow";

    private Win32ClipboardInterop.WndProcDelegate? _wndProc;
    private GCHandle _wndProcHandle;
    private IntPtr _hwnd;
    private ushort _classAtom;
    private IntPtr _hInstance;

    public WindowsClipboardWatcher(LogService log) : base(log)
    {
    }

    protected override void OpenWatch()
    {
        // HWND creation must happen on a thread with a message pump. UI thread is the simplest source.
        // Do NOT use InvokeAsync(...).Wait() because Start() is invoked at app start
        // (on the UI thread), which would self-deadlock if the dispatcher does not inline same-thread invokes.
        // Use CheckAccess + direct call when already on the UI thread; Dispatcher.UIThread.Invoke
        // (synchronous, cross-thread safe) otherwise.
        if (Dispatcher.UIThread.CheckAccess())
        {
            CreateMessageWindow();
        }
        else
        {
            Dispatcher.UIThread.Invoke(CreateMessageWindow);
        }
    }

    private void CreateMessageWindow()
    {
        _hInstance = Win32ClipboardInterop.GetModuleHandle(null);

        _wndProc = OnWndProc;
        _wndProcHandle = GCHandle.Alloc(_wndProc); // prevent GC of the marshalled delegate

        // A failure below leaves CloseWatch to release what was created so far.
        var wc = new Win32ClipboardInterop.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<Win32ClipboardInterop.WNDCLASSEX>(),
            style = 0,
            lpfnWndProc = _wndProc,
            cbClsExtra = 0,
            cbWndExtra = 0,
            hInstance = _hInstance,
            hIcon = IntPtr.Zero,
            hCursor = IntPtr.Zero,
            hbrBackground = IntPtr.Zero,
            lpszMenuName = null,
            lpszClassName = ClassName,
            hIconSm = IntPtr.Zero
        };
        _classAtom = Win32ClipboardInterop.RegisterClassEx(ref wc);
        if (_classAtom == 0) throw Failure("RegisterClassEx");

        _hwnd = Win32ClipboardInterop.CreateWindowEx(
            dwExStyle: 0,
            lpClassName: ClassName,
            lpWindowName: null,
            dwStyle: 0,
            x: 0, y: 0, nWidth: 0, nHeight: 0,
            hWndParent: Win32ClipboardInterop.HWND_MESSAGE,
            hMenu: IntPtr.Zero,
            hInstance: _hInstance,
            lpParam: IntPtr.Zero);
        if (_hwnd == IntPtr.Zero) throw Failure("CreateWindowEx");

        if (!Win32ClipboardInterop.AddClipboardFormatListener(_hwnd)) throw Failure("AddClipboardFormatListener");

        Log.Info("clipboard: WindowsClipboardWatcher started (HWND_MESSAGE)");
    }

    // Reads the error code first: any other call may overwrite it.
    private static InvalidOperationException Failure(string function)
    {
        var error = Marshal.GetLastWin32Error();
        return new InvalidOperationException($"{function} failed errno={error}");
    }

    private IntPtr OnWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == Win32ClipboardInterop.WM_CLIPBOARDUPDATE)
        {
            // Offload the read so the pump is never blocked by the 5x10ms retry loop.
            ThreadPool.QueueUserWorkItem(_ => TryReadAndRaise());
            return IntPtr.Zero;
        }
        return Win32ClipboardInterop.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void TryReadAndRaise()
    {
        // 5 attempts with 10ms delay; final failure logs at warning and returns.
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (Win32ClipboardInterop.OpenClipboard(_hwnd))
            {
                try
                {
                    var hData = Win32ClipboardInterop.GetClipboardData((uint)Win32ClipboardInterop.CF_UNICODETEXT);
                    if (hData == IntPtr.Zero) return; // empty / non-text -- do NOT raise

                    var locked = Win32ClipboardInterop.GlobalLock(hData);
                    if (locked == IntPtr.Zero) return;
                    try
                    {
                        var text = Marshal.PtrToStringUni(locked);
                        if (text != null) RaiseClipboardChanged(text);
                    }
                    finally { Win32ClipboardInterop.GlobalUnlock(hData); }
                    return;
                }
                finally { Win32ClipboardInterop.CloseClipboard(); }
            }

            Log.Debug($"clipboard: OpenClipboard attempt {attempt + 1} failed errno={Marshal.GetLastWin32Error()}");
            Thread.Sleep(10);
        }
        Log.Warning("clipboard: OpenClipboard failed after 5 retries; skipping silently");
    }

    protected override void CloseWatch()
    {
        // Dispatch teardown to UI thread, but avoid InvokeAsync(...).Wait() self-deadlock
        // when called from the UI thread itself.
        Action teardown = () =>
        {
            if (_hwnd != IntPtr.Zero)
            {
                Win32ClipboardInterop.RemoveClipboardFormatListener(_hwnd);
                Win32ClipboardInterop.DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
            if (_classAtom != 0)
            {
                Win32ClipboardInterop.UnregisterClass(ClassName, _hInstance);
                _classAtom = 0;
            }
            // Only after the native window is gone, when no more callbacks are possible.
            if (_wndProcHandle.IsAllocated) _wndProcHandle.Free();
            _wndProc = null;
        };

        if (Dispatcher.UIThread.CheckAccess())
        {
            teardown();
        }
        else
        {
            Dispatcher.UIThread.Invoke(teardown);
        }
    }
}
