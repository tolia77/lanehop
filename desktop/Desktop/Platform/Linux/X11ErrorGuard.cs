using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Desktop.Native;

namespace Desktop.Platform.Linux;

/// <summary>
/// Survives protocol errors on our own X11 connections. Without a handler Xlib ends the process,
/// and a resolution change can make any capture request fail.
/// </summary>
/// <remarks>
/// Xlib has one handler for the whole process, and the window toolkit sets its own. Errors on
/// connections that are not watched here therefore go to the handler that was there before.
/// </remarks>
internal static unsafe class X11ErrorGuard
{
    /// <summary>Last error code per watched connection; 0 while there is none.</summary>
    private static readonly ConcurrentDictionary<IntPtr, byte> LastErrors = new();

    /// <summary>Handler that was there before ours. Settable for tests, which have no X library.</summary>
    internal static IntPtr Previous { get; set; }

    [ThreadStatic] private static bool _forwarding;

    private static IntPtr Handler => (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, X11Interop.XErrorEvent*, int>)&OnError;

    public static void Watch(IntPtr display)
    {
        Register(display);
        Install();
    }

    /// <summary>The part of <see cref="Watch"/> that needs no X library.</summary>
    internal static void Register(IntPtr display) => LastErrors[display] = 0;

    /// <summary>Call right before closing the connection: its address can be reused afterwards.</summary>
    public static void Unwatch(IntPtr display)
    {
        X11Interop.XSync(display, false); // collects errors that are still on their way
        LastErrors.TryRemove(display, out _);
    }

    /// <summary>Puts the handler back if somebody replaced it. Cheap enough to call before every request.</summary>
    public static void Install()
    {
        var replaced = X11Interop.XSetErrorHandler(Handler);
        if (replaced != Handler) Previous = replaced;
    }

    /// <summary>Returns and forgets the last error on a watched connection, 0 if there was none.</summary>
    public static byte TakeError(IntPtr display) =>
        LastErrors.TryGetValue(display, out var code) && LastErrors.TryUpdate(display, 0, code) ? code : (byte)0;

    /// <summary>False when the connection is not ours and the error belongs to the previous handler.</summary>
    private static bool TryRecord(IntPtr display, byte code)
    {
        if (!LastErrors.ContainsKey(display)) return false;
        LastErrors[display] = code;
        return true;
    }

    // Xlib calls this in the middle of a request: no X11 calls, no logging, no exceptions.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnError(IntPtr display, X11Interop.XErrorEvent* error) => Handle(display, (IntPtr)error);

    internal static int Handle(IntPtr display, IntPtr errorEvent)
    {
        var error = (X11Interop.XErrorEvent*)errorEvent;
        if (TryRecord(display, error->error_code)) return 0;

        // A handler that calls us back in turn would otherwise never end.
        var previous = (delegate* unmanaged[Cdecl]<IntPtr, X11Interop.XErrorEvent*, int>)Previous;
        if (previous == null || _forwarding) return 0;
        _forwarding = true;
        try { return previous(display, error); }
        finally { _forwarding = false; }
    }
}
