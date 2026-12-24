using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using static Native;

/// <summary>
/// A kernel-level keyboard and absolute pointer (uinput). Only the letters of "lanehop" and
/// Backspace are registered. There is deliberately no Enter, so this cannot submit a login.
/// </summary>
internal sealed unsafe class FakeInput : IDisposable
{
    private const int Range = 65535;
    private const ushort Backspace = 14;
    private static readonly ushort[] Lanehop = [38, 30, 49, 18, 35, 24, 25];

    private readonly int _keyboard = Create("lanehop-test-keyboard", [.. Lanehop, Backspace], absolute: false);
    private readonly int _pointer = Create("lanehop-test-pointer", [0x110, 0x111], absolute: true);

    public void MoveTo(double x, double y)
    {
        Emit(_pointer, 3, 0, (int)(x * Range));
        Emit(_pointer, 3, 1, (int)(y * Range));
        Emit(_pointer, 0, 0, 0);
    }

    public void TypeLanehop() { foreach (ushort k in Lanehop) Tap(k); }

    public void Erase() { foreach (ushort _ in Lanehop) Tap(Backspace); }

    private void Tap(ushort key)
    {
        Emit(_keyboard, 1, key, 1);
        Emit(_keyboard, 0, 0, 0);
        Thread.Sleep(30);
        Emit(_keyboard, 1, key, 0);
        Emit(_keyboard, 0, 0, 0);
        Thread.Sleep(60);
    }

    private static int Create(string name, ushort[] keys, bool absolute)
    {
        int fd = open("/dev/uinput", O_WRONLY | O_NONBLOCK | O_CLOEXEC);
        if (fd < 0) throw new InvalidOperationException($"cannot open /dev/uinput, errno {Marshal.GetLastPInvokeError()}");
        Io(fd, 0x40045564, 1);
        foreach (ushort k in keys) Io(fd, 0x40045565, k);
        byte* abs = stackalloc byte[28];
        if (absolute)
        {
            Io(fd, 0x40045564, 3);
            foreach (ushort axis in new ushort[] { 0, 1 })
            {
                Io(fd, 0x40045567, axis);
                new Span<byte>(abs, 28).Clear();
                *(ushort*)abs = axis;
                *(int*)(abs + 12) = Range;
                Io(fd, 0x401C5504, (nint)abs);
            }
        }
        var setup = new byte[92];
        BinaryPrimitives.WriteUInt16LittleEndian(setup, 6); // BUS_VIRTUAL
        Encoding.ASCII.GetBytes(name).CopyTo(setup, 8);
        fixed (byte* p = setup) Io(fd, 0x405C5503, (nint)p);
        Io(fd, 0x5501, 0);
        return fd;
    }

    private static void Io(int fd, nuint request, nint arg)
    {
        if (ioctl(fd, request, arg) < 0)
            throw new InvalidOperationException($"uinput 0x{request:X} failed, errno {Marshal.GetLastPInvokeError()}");
    }

    private static void Emit(int fd, ushort type, ushort code, int value)
    {
        byte* e = stackalloc byte[24];
        new Span<byte>(e, 24).Clear();
        *(ushort*)(e + 16) = type;
        *(ushort*)(e + 18) = code;
        *(int*)(e + 20) = value;
        if (write(fd, e, 24) != 24) throw new InvalidOperationException("uinput write failed");
    }

    public void Dispose()
    {
        close(_keyboard);
        close(_pointer);
    }
}
