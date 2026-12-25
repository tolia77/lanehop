using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace ScreenHelper;

/// <summary>
/// A keyboard or mouse created through the kernel's uinput, which every desktop treats as a real
/// one. When its file is closed, also by the end of this process, the kernel releases its keys and
/// removes it.
/// </summary>
internal sealed unsafe class KernelDevice : IVirtualDevice
{
    public const string KeyboardName = "Lanehop keyboard", PointerName = "Lanehop pointer";

    /// <summary>Positions on the desktop go from 0 to this.</summary>
    private const int MaxPosition = ushort.MaxValue;

    private const string Path = "/dev/uinput";
    private const int OpenWriteOnly = 1, OpenNonBlocking = 0x800, OpenCloseOnExec = 0x80000;
    private const nuint SetEventType = 0x40045564, SetKey = 0x40045565, SetRelative = 0x40045566, SetAbsolute = 0x40045567;
    private const nuint SetUpDevice = 0x405C5503, SetUpAbsolute = 0x401C5504, CreateDevice = 0x5501;
    private const ushort VirtualBus = 6;
    private const int SetupSize = 92, AbsoluteSetupSize = 28, EventSize = 24;

    private int _fd;

    private KernelDevice(int fd) => _fd = fd;

    /// <summary>Throws <see cref="IOException"/> when the kernel does not allow it.</summary>
    public static (IVirtualDevice Keyboard, IVirtualDevice Pointer) OpenBoth()
    {
        var keyboard = Open(KeyboardName, KeyList.All);
        try
        {
            return (keyboard, Open(PointerName, VirtualInput.Buttons, isPointer: true));
        }
        catch
        {
            keyboard.Dispose();
            throw;
        }
    }

    public void Report(params ReadOnlySpan<DeviceEvent> changes)
    {
        // struct input_event: the time, which the kernel fills in, then type, code and value. A last
        // one with only zeros says that the changes belong together.
        int size = (changes.Length + 1) * EventSize;
        Span<byte> data = stackalloc byte[size];
        data.Clear();
        for (int i = 0; i < changes.Length; i++)
        {
            var e = data[(i * EventSize + 16)..];
            BinaryPrimitives.WriteUInt16LittleEndian(e, changes[i].Type);
            BinaryPrimitives.WriteUInt16LittleEndian(e[2..], changes[i].Code);
            BinaryPrimitives.WriteInt32LittleEndian(e[4..], changes[i].Value);
        }
        fixed (byte* d = data)
            if (write(_fd, d, (nuint)size) != size) throw Failure("writing to a virtual device");
    }

    public void Dispose()
    {
        int fd = Interlocked.Exchange(ref _fd, -1);
        if (fd >= 0) close(fd);
    }

    private static KernelDevice Open(string name, IEnumerable<ushort> keys, bool isPointer = false)
    {
        int fd = open(Path, OpenWriteOnly | OpenNonBlocking | OpenCloseOnExec);
        if (fd < 0) throw Failure($"opening {Path}");
        var device = new KernelDevice(fd);
        try
        {
            Control(fd, SetEventType, VirtualInput.KeyType);
            foreach (ushort key in keys) Control(fd, SetKey, key);
            if (isPointer)
            {
                Control(fd, SetEventType, VirtualInput.RelativeType);
                Control(fd, SetRelative, VirtualInput.Wheel);
                Control(fd, SetRelative, VirtualInput.WheelFine);
                Control(fd, SetEventType, VirtualInput.AbsoluteType);
                AddAxis(fd, VirtualInput.AbsoluteX);
                AddAxis(fd, VirtualInput.AbsoluteY);
            }

            var setup = new byte[SetupSize]; // struct uinput_setup: bus, three numbers, name
            BinaryPrimitives.WriteUInt16LittleEndian(setup, VirtualBus);
            Encoding.ASCII.GetBytes(name, setup.AsSpan(8));
            fixed (byte* s = setup) Control(fd, SetUpDevice, (nint)s);
            Control(fd, CreateDevice, 0);
            return device;
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    private static void AddAxis(int fd, ushort axis)
    {
        Control(fd, SetAbsolute, axis);
        var setup = new byte[AbsoluteSetupSize]; // struct uinput_abs_setup: axis, value, lowest, highest
        BinaryPrimitives.WriteUInt16LittleEndian(setup, axis);
        BinaryPrimitives.WriteInt32LittleEndian(setup.AsSpan(12), MaxPosition);
        fixed (byte* s = setup) Control(fd, SetUpAbsolute, (nint)s);
    }

    private static void Control(int fd, nuint request, nint argument)
    {
        if (ioctl(fd, request, argument) < 0) throw Failure("setting up a virtual device");
    }

    private static IOException Failure(string what) =>
        new($"{what} failed: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError())}");

    [DllImport("libc", SetLastError = true)]
    private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int ioctl(int fd, nuint request, nint argument);
    [DllImport("libc", SetLastError = true)] private static extern nint write(int fd, byte* data, nuint size);
    [DllImport("libc")] private static extern int close(int fd);
}
