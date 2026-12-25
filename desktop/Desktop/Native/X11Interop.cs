using System.Runtime.InteropServices;

namespace Desktop.Native;

/// <summary>
/// X11 and XShm PInvoke declarations for Linux screen capture.
/// </summary>
internal static class X11Interop
{
    private const string LibX11 = "libX11.so.6";
    private const string LibXext = "libXext.so.6";
    private const string LibXtst = "libXtst.so.6";
    private const string LibXfixes = "libXfixes.so.3";
    private const string LibXrandr = "libXrandr.so.2";
    private const string LibC = "libc";

    // --- X11 constants ---
    public const int ZPixmap = 2;
    public const ulong AllPlanes = unchecked((ulong)~0L);

    // --- POSIX shared memory constants ---
    public const int IPC_PRIVATE = 0;
    public const int IPC_CREAT = 0x200;
    public const int IPC_RMID = 0;
    public const int SHM_R = 0x100;
    public const int SHM_W = 0x80;

    // --- XImage structure ---
    [StructLayout(LayoutKind.Sequential)]
    public struct XImage
    {
        public int width;
        public int height;
        public int xoffset;
        public int format;
        public IntPtr data;
        public int byte_order;
        public int bitmap_unit;
        public int bitmap_bit_order;
        public int bitmap_pad;
        public int depth;
        public int bytes_per_line;
        public int bits_per_pixel;
        public ulong red_mask;
        public ulong green_mask;
        public ulong blue_mask;
        public IntPtr obdata;
    }

    // --- XShmSegmentInfo structure ---
    [StructLayout(LayoutKind.Sequential)]
    public struct XShmSegmentInfo
    {
        public ulong shmseg;    // ShmSeg (unsigned long)
        public int shmid;       // int
        public IntPtr shmaddr;  // char*
        public int readOnly;    // Bool (int)
    }

    // --- Core X11 functions (libX11.so.6) ---

    [DllImport(LibX11)]
    public static extern int XInitThreads();

    [DllImport(LibX11)]
    public static extern IntPtr XOpenDisplay(string? display);

    [DllImport(LibX11)]
    public static extern int XCloseDisplay(IntPtr display);

    [DllImport(LibX11)]
    public static extern int XDefaultScreen(IntPtr display);

    [DllImport(LibX11)]
    public static extern IntPtr XRootWindow(IntPtr display, int screen);

    /// <summary>Asks the server, unlike <c>XDisplayWidth</c>, which keeps the size from the start.</summary>
    [DllImport(LibX11)]
    public static extern int XGetGeometry(
        IntPtr display, IntPtr drawable, out IntPtr root,
        out int x, out int y, out uint width, out uint height,
        out uint borderWidth, out uint depth);

    [DllImport(LibX11)]
    public static extern IntPtr XGetImage(
        IntPtr display, IntPtr drawable,
        int x, int y, uint width, uint height,
        ulong planeMask, int format);

    [DllImport(LibX11)]
    public static extern int XDestroyImage(IntPtr image);

    [DllImport(LibX11)]
    public static extern IntPtr XDefaultVisual(IntPtr display, int screen);

    [DllImport(LibX11)]
    public static extern int XDefaultDepth(IntPtr display, int screen);

    // --- XShm extension functions (libXext.so.6) ---

    [DllImport(LibXext)]
    public static extern int XShmQueryExtension(IntPtr display);

    [DllImport(LibXext)]
    public static extern IntPtr XShmCreateImage(
        IntPtr display, IntPtr visual, uint depth,
        int format, IntPtr data,
        ref XShmSegmentInfo shminfo,
        uint width, uint height);

    [DllImport(LibXext)]
    public static extern int XShmAttach(IntPtr display, ref XShmSegmentInfo shminfo);

    [DllImport(LibXext)]
    public static extern int XShmDetach(IntPtr display, ref XShmSegmentInfo shminfo);

    [DllImport(LibXext)]
    public static extern int XShmGetImage(
        IntPtr display, IntPtr drawable,
        IntPtr image,
        int x, int y, ulong planeMask);

    // --- DPMS extension functions (libXext.so.6) ---

    /// <summary>Power level of a monitor that is on; the higher levels are all forms of sleep.</summary>
    public const ushort DPMSModeOn = 0;

    [DllImport(LibXext)]
    public static extern int DPMSQueryExtension(IntPtr display, out int eventBase, out int errorBase);

    [DllImport(LibXext)]
    public static extern int DPMSCapable(IntPtr display);

    [DllImport(LibXext)]
    public static extern int DPMSInfo(IntPtr display, out ushort powerLevel, out byte enabled);

    [DllImport(LibXext)]
    public static extern int DPMSForceLevel(IntPtr display, ushort powerLevel);

    // --- POSIX shared memory functions (libc) ---

    [DllImport(LibC, SetLastError = true)]
    public static extern int shmget(int key, nint size, int shmflg);

    [DllImport(LibC, SetLastError = true)]
    public static extern IntPtr shmat(int shmid, IntPtr shmaddr, int shmflg);

    [DllImport(LibC, SetLastError = true)]
    public static extern int shmdt(IntPtr shmaddr);

    [DllImport(LibC, SetLastError = true)]
    public static extern int shmctl(int shmid, int cmd, IntPtr buf);

    // --- XTEST extension functions (libXtst.so.6) ---

    [DllImport(LibXtst)]
    public static extern bool XTestQueryExtension(
        IntPtr display, out int event_base, out int error_base,
        out int major_version, out int minor_version);

    [DllImport(LibXtst)]
    public static extern void XTestFakeKeyEvent(
        IntPtr display, uint keycode, bool is_press, ulong delay);

    [DllImport(LibXtst)]
    public static extern void XTestFakeButtonEvent(
        IntPtr display, uint button, bool is_press, ulong delay);

    [DllImport(LibXtst)]
    public static extern void XTestFakeMotionEvent(
        IntPtr display, int screen_number, int x, int y, ulong delay);

    // --- Keysym conversion (libX11.so.6) ---

    [DllImport(LibX11)]
    public static extern uint XKeysymToKeycode(IntPtr display, ulong keysym);

    [DllImport(LibX11)]
    public static extern int XFlush(IntPtr display);

    /// <summary>The state has the modifiers that are held or locked.</summary>
    [DllImport(LibX11)]
    public static extern bool XQueryPointer(
        IntPtr display, IntPtr w, out IntPtr root, out IntPtr child,
        out int rootX, out int rootY, out int winX, out int winY, out uint state);

    /// <summary>Caps Lock, in the state of the keyboard and as a modifier to lock.</summary>
    public const uint LockMask = 2;

    /// <summary>The keyboard that all others feed.</summary>
    public const uint XkbUseCoreKbd = 0x100;

    /// <summary>Sets which of the chosen modifiers are locked, without pressing a key.</summary>
    [DllImport(LibX11)]
    public static extern bool XkbLockModifiers(IntPtr display, uint device, uint affect, uint values);

    // --- keyboard.typeText: spare-keycode keysym remapping (xdotool-style Unicode entry) ---

    [DllImport(LibX11)]
    public static extern int XDisplayKeycodes(IntPtr display, out int minKeycodes, out int maxKeycodes);

    /// <summary>Returns a KeySym* array (XFree after use); keysymsPerKeycode entries per keycode.</summary>
    [DllImport(LibX11)]
    public static extern IntPtr XGetKeyboardMapping(IntPtr display, byte firstKeycode, int keycodeCount, out int keysymsPerKeycode);

    [DllImport(LibX11)]
    public static extern int XChangeKeyboardMapping(IntPtr display, int firstKeycode, int keysymsPerKeycode, ulong[] keysyms, int numCodes);

    [DllImport(LibX11)]
    public static extern int XSync(IntPtr display, bool discard);

    // --- Clipboard change detection (XFixes + selection management) ---

    // XFixes selection-owner-notify mask
    public const uint XFixesSetSelectionOwnerNotifyMask = 1u << 0;
    // XFixesSelectionNotify is event type 0 within the XFixes event range; the
    // actual numeric event code is (eventBase + 0) where eventBase comes from
    // XFixesQueryExtension. We compare with that sum at the call site.

    // Standard X event opcodes we dispatch on
    public const int PropertyNotify = 28;
    public const int SelectionClear = 29;
    public const int SelectionRequest = 30;
    public const int SelectionNotify = 31;

    // XSelectInput mask for PropertyNotify, and the two values of its state field
    public const long PropertyChangeMask = 1L << 22;
    public const int PropertyNewValue = 0;
    public const int PropertyDelete = 1;

    // XChangeProperty
    public const int PropModeReplace = 0;
    /// <summary>The predefined atoms for a list of atoms, an integer and Latin-1 text.</summary>
    public static readonly IntPtr XA_ATOM = 4;
    public static readonly IntPtr XA_INTEGER = 19;
    public static readonly IntPtr XA_STRING = 31;

    // For XGetWindowProperty(reqType: IntPtr.Zero) -> AnyPropertyType
    public static readonly IntPtr AnyPropertyType = IntPtr.Zero;

    // X event union -- C declares XEvent as `union _XEvent { int type; ...; long pad[24]; }`.
    // On 64-bit Linux: 24 * sizeof(long) = 192 bytes. We pin the struct size explicitly so XNextEvent
    // can never write past our allocation, and we document the layout assumption.
    //
    // NOTE: 32-bit Linux is NOT supported by this struct -- C's `long` is 4 bytes there but C# `long`
    // is always 8 bytes. The Sequential layout would over-pad; XNextEvent writes 24*4=96 bytes leaving
    // the upper bytes uninitialised. The desktop build targets x86_64 only, so this is intentional.
    [StructLayout(LayoutKind.Sequential, Size = 192)]
    public struct XEvent
    {
        public int type;
        public long pad0; public long pad1; public long pad2; public long pad3;
        public long pad4; public long pad5; public long pad6; public long pad7;
        public long pad8; public long pad9; public long pad10; public long pad11;
        public long pad12; public long pad13; public long pad14; public long pad15;
        public long pad16; public long pad17; public long pad18; public long pad19;
        public long pad20; public long pad21; public long pad22;
    }

    // The events below overlay XEvent. IntPtr stands for C's `long`, which has the same size on
    // 64-bit Linux.

    [StructLayout(LayoutKind.Sequential)]
    public struct XFixesSelectionNotifyEvent
    {
        public int type;
        public IntPtr serial;
        public int send_event;
        public IntPtr display;
        public IntPtr window;
        public int subtype;
        public IntPtr owner;
        public IntPtr selection;
        public IntPtr timestamp;
        public IntPtr selection_timestamp;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XSelectionRequestEvent
    {
        public int type;
        public IntPtr serial;
        public int send_event;
        public IntPtr display;
        public IntPtr owner;
        public IntPtr requestor;
        public IntPtr selection;
        public IntPtr target;
        public IntPtr property;
        public IntPtr time;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XSelectionEvent
    {
        public int type;
        public IntPtr serial;
        public int send_event;
        public IntPtr display;
        public IntPtr requestor;
        public IntPtr selection;
        public IntPtr target;
        public IntPtr property;
        public IntPtr time;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XSelectionClearEvent
    {
        public int type;
        public IntPtr serial;
        public int send_event;
        public IntPtr display;
        public IntPtr window;
        public IntPtr selection;
        public IntPtr time;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XPropertyEvent
    {
        public int type;
        public IntPtr serial;
        public int send_event;
        public IntPtr display;
        public IntPtr window;
        public IntPtr atom;
        public IntPtr time;
        public int state;
    }

    // --- libXfixes ---

    [DllImport(LibXfixes)]
    public static extern int XFixesQueryExtension(IntPtr display, out int eventBase, out int errorBase);

    [DllImport(LibXfixes)]
    public static extern int XFixesQueryVersion(IntPtr display, out int major, out int minor);

    [DllImport(LibXfixes)]
    public static extern void XFixesSelectSelectionInput(IntPtr display, IntPtr window, IntPtr selection, uint mask);

    // --- libX11: atoms, windows, selections ---

    [DllImport(LibX11, CharSet = CharSet.Ansi)]
    public static extern IntPtr XInternAtom(IntPtr display, string name, bool onlyIfExists);

    /// <summary>Free the name with <see cref="XFree"/>.</summary>
    [DllImport(LibX11)]
    public static extern IntPtr XGetAtomName(IntPtr display, IntPtr atom);

    [DllImport(LibX11)]
    public static extern IntPtr XCreateSimpleWindow(
        IntPtr display, IntPtr parent,
        int x, int y, uint width, uint height,
        uint borderWidth, ulong border, ulong background);

    [DllImport(LibX11)]
    public static extern int XDestroyWindow(IntPtr display, IntPtr window);

    [DllImport(LibX11)]
    public static extern int XConvertSelection(
        IntPtr display, IntPtr selection, IntPtr target,
        IntPtr property, IntPtr requestor, IntPtr time);

    [DllImport(LibX11)]
    public static extern int XSetSelectionOwner(IntPtr display, IntPtr selection, IntPtr owner, IntPtr time);

    [DllImport(LibX11)]
    public static extern IntPtr XGetSelectionOwner(IntPtr display, IntPtr selection);

    [DllImport(LibX11)]
    public static extern int XSelectInput(IntPtr display, IntPtr window, IntPtr eventMask);

    /// <summary>Format 8: <paramref name="count"/> bytes.</summary>
    [DllImport(LibX11)]
    public static extern unsafe int XChangeProperty(
        IntPtr display, IntPtr window, IntPtr property, IntPtr type,
        int format, int mode, byte* data, int count);

    /// <summary>Format 32: <paramref name="count"/> C longs, although only 32 bits of each are used.</summary>
    [DllImport(LibX11)]
    public static extern int XChangeProperty(
        IntPtr display, IntPtr window, IntPtr property, IntPtr type,
        int format, int mode, IntPtr[] data, int count);

    [DllImport(LibX11)]
    public static extern int XDeleteProperty(IntPtr display, IntPtr window, IntPtr property);

    /// <summary>Largest request in 4-byte units, or 0 when only <see cref="XMaxRequestSize"/> applies.</summary>
    [DllImport(LibX11)]
    public static extern IntPtr XExtendedMaxRequestSize(IntPtr display);

    [DllImport(LibX11)]
    public static extern IntPtr XMaxRequestSize(IntPtr display);

    [DllImport(LibX11)]
    public static extern int XConnectionNumber(IntPtr display);

    [DllImport(LibX11)]
    public static extern int XGetWindowProperty(
        IntPtr display, IntPtr w, IntPtr property,
        IntPtr offset, IntPtr length, bool delete, IntPtr reqType,
        out IntPtr actualType, out int actualFormat,
        out IntPtr nItems, out IntPtr bytesAfter,
        out IntPtr prop);

    [DllImport(LibX11)]
    public static extern int XFree(IntPtr data);

    [DllImport(LibX11)]
    public static extern int XPending(IntPtr display);

    [DllImport(LibX11)]
    public static extern int XNextEvent(IntPtr display, out XEvent eventOut);

    [DllImport(LibX11)]
    public static extern int XSendEvent(IntPtr display, IntPtr w, bool propagate, long eventMask, ref XEvent eventSend);

    // --- libc: waiting for the X connection and for another thread at once ---

    public const short POLLIN = 1;
    public const short POLLOUT = 4;
    public const int EFD_NONBLOCK = 0x800;
    public const int EFD_CLOEXEC = 0x80000;

    [StructLayout(LayoutKind.Sequential)]
    public struct PollFd
    {
        public int fd;
        public short events;
        public short revents;
    }

    [DllImport(LibC, SetLastError = true)]
    public static extern int poll([In, Out] PollFd[] fds, nuint count, int timeoutMs);

    [DllImport(LibC, SetLastError = true)]
    public static extern int eventfd(uint initialValue, int flags);

    [DllImport(LibC, SetLastError = true)]
    public static extern nint read(int fd, ref ulong value, nuint count);

    [DllImport(LibC, SetLastError = true)]
    public static extern nint write(int fd, ref ulong value, nuint count);

    [DllImport(LibC, SetLastError = true)]
    public static extern int close(int fd);

    // --- Monitors (libXrandr, RandR 1.5) ---

    [StructLayout(LayoutKind.Sequential)]
    public struct XRRMonitorInfo
    {
        public IntPtr name;      // Atom
        public int primary;      // Bool
        public int automatic;    // Bool
        public int noutput;
        public int x;
        public int y;
        public int width;
        public int height;
        public int mwidth;
        public int mheight;
        public IntPtr outputs;   // RROutput*
    }

    [DllImport(LibXrandr)]
    public static extern int XRRQueryExtension(IntPtr display, out int eventBase, out int errorBase);

    [DllImport(LibXrandr)]
    public static extern int XRRQueryVersion(IntPtr display, out int major, out int minor);

    /// <summary>Returns an array of <see cref="XRRMonitorInfo"/>; free it with <see cref="XRRFreeMonitors"/>.</summary>
    [DllImport(LibXrandr)]
    public static extern IntPtr XRRGetMonitors(IntPtr display, IntPtr window, int getActive, out int count);

    [DllImport(LibXrandr)]
    public static extern void XRRFreeMonitors(IntPtr monitors);

    // --- Protocol errors ---

    [StructLayout(LayoutKind.Sequential)]
    public struct XErrorEvent
    {
        public int type;
        public IntPtr display;
        public UIntPtr resourceid;
        public UIntPtr serial;
        public byte error_code;
        public byte request_code;
        public byte minor_code;
    }

    /// <summary>Sets the handler for the whole process and returns the previous one.</summary>
    [DllImport(LibX11)]
    public static extern IntPtr XSetErrorHandler(IntPtr handler);
}
