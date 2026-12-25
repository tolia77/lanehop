using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace HelperProtocol;

/// <summary>Process and user on the other end, as the kernel vouches for them.</summary>
public readonly record struct Caller(int Pid, uint Uid);

/// <summary>One received message. The receiver owns the descriptors.</summary>
/// <param name="Sender">
/// Who sent this very message. Null unless the socket came from <see cref="Accept"/>.
/// </param>
public readonly record struct Received(int Length, int[] Descriptors, Caller? Sender)
{
    /// <summary>The other side closed the connection.</summary>
    public bool IsClosed => Length == 0;
}

/// <summary>
/// Local socket that keeps message boundaries and can pass file descriptors along. Never waits
/// longer than asked. Failures are <see cref="IOException"/>, waiting too long is
/// <see cref="TimeoutException"/>. For one thread at a time, except <see cref="Shutdown"/>.
/// </summary>
public sealed unsafe class HelperSocket : IDisposable
{
    private const int Unix = 1, SeqPacket = 5, NonBlocking = 0x800, CloseOnExec = 0x80000;
    private const int SolSocket = 1, SoPassCred = 16, SoPeerCred = 17, ScmRights = 1, ScmCredentials = 2;
    private const int MsgCTrunc = 0x8, MsgTrunc = 0x20, MsgNoSignal = 0x4000, MsgCloseOnExec = 0x40000000;
    private const short PollIn = 1, PollOut = 4;
    private const int Interrupted = 4, TryAgain = 11;
    private const int ControlHeader = 16, CredentialsSize = 12;
    private const int ControlSize = 2 * ControlHeader + CredentialsSize + 4 + Messages.MaxDescriptors * sizeof(int);

    private int _fd;

    private HelperSocket(int fd) => _fd = fd;

    public static HelperSocket Connect(string path)
    {
        var socket = Create();
        try
        {
            var address = Address(path);
            fixed (byte* a = address)
                if (connect(socket._fd, a, (uint)address.Length) != 0) throw Failure("connect");
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Replaces a socket left behind at the same path. Every local user can connect.</summary>
    public static HelperSocket Listen(string path)
    {
        var socket = Create();
        try
        {
            File.Delete(path);
            var address = Address(path);
            fixed (byte* a = address)
                if (bind(socket._fd, a, (uint)address.Length) != 0) throw Failure("bind");
            PassCredentials(socket._fd);
            if (chmod(path, 0x1B6 /* 0666 */) != 0) throw Failure("chmod");
            if (listen(socket._fd, 128) != 0) throw Failure("listen");
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Waits for a caller for as long as it takes. Null when nobody was accepted.</summary>
    public HelperSocket? Accept()
    {
        Wait(PollIn, Timeout.InfiniteTimeSpan);
        int fd = accept4(_fd, null, null, NonBlocking | CloseOnExec);
        if (fd < 0) return null;
        var accepted = new HelperSocket(fd);
        try
        {
            PassCredentials(fd);
            return accepted;
        }
        catch
        {
            accepted.Dispose();
            throw;
        }
    }

    /// <summary>Who opened the connection. That process may have passed it on since.</summary>
    public Caller Peer()
    {
        int* credentials = stackalloc int[3];
        uint length = CredentialsSize;
        if (getsockopt(_fd, SolSocket, SoPeerCred, credentials, ref length) != 0) throw Failure("getsockopt");
        return new Caller(credentials[0], (uint)credentials[1]);
    }

    public void Send(ReadOnlySpan<byte> message, ReadOnlySpan<int> descriptors, TimeSpan timeout)
    {
        byte* control = stackalloc byte[ControlSize];
        new Span<byte>(control, ControlSize).Clear();
        fixed (byte* data = message)
        {
            var part = new IoVec { Base = data, Length = (nuint)message.Length };
            var header = new MsgHdr { Parts = &part, PartCount = 1 };
            if (!descriptors.IsEmpty)
            {
                int size = ControlHeader + descriptors.Length * sizeof(int);
                *(nuint*)control = (nuint)size;
                *(int*)(control + 8) = SolSocket;
                *(int*)(control + 12) = ScmRights;
                descriptors.CopyTo(new Span<int>(control + ControlHeader, Messages.MaxDescriptors));
                header.Control = control;
                header.ControlLength = (nuint)Align(size);
            }

            long started = Stopwatch.GetTimestamp();
            while (sendmsg(_fd, &header, MsgNoSignal) < 0)
            {
                int error = Marshal.GetLastPInvokeError();
                if (error == TryAgain) Wait(PollOut, Left(timeout, started));
                else if (error != Interrupted) throw Failure("sendmsg", error);
            }
        }
    }

    public Received Receive(Span<byte> buffer, TimeSpan timeout)
    {
        byte* control = stackalloc byte[ControlSize];
        long started = Stopwatch.GetTimestamp();
        fixed (byte* data = buffer)
        {
            while (true)
            {
                Wait(PollIn, Left(timeout, started));
                var part = new IoVec { Base = data, Length = (nuint)buffer.Length };
                var header = new MsgHdr
                {
                    Parts = &part, PartCount = 1, Control = control, ControlLength = ControlSize,
                };
                nint length = recvmsg(_fd, &header, MsgCloseOnExec);
                if (length < 0)
                {
                    int error = Marshal.GetLastPInvokeError();
                    if (error is Interrupted or TryAgain) continue;
                    throw Failure("recvmsg", error);
                }

                var (descriptors, sender) = ReadControl(control, (int)header.ControlLength);
                if ((header.Flags & (MsgTrunc | MsgCTrunc)) == 0)
                    return new Received((int)length, descriptors, sender);
                foreach (int descriptor in descriptors) CloseDescriptor(descriptor);
                throw new IOException("the message is too long");
            }
        }
    }

    /// <summary>Ends every wait on this socket, from any thread.</summary>
    public void Shutdown() => shutdown(_fd, 2);

    public void Dispose()
    {
        int fd = Interlocked.Exchange(ref _fd, -1);
        if (fd >= 0) close(fd);
    }

    public static void CloseDescriptor(int descriptor) => close(descriptor);

    private static HelperSocket Create()
    {
        int fd = socket(Unix, SeqPacket | NonBlocking | CloseOnExec, 0);
        return fd >= 0 ? new HelperSocket(fd) : throw Failure("socket");
    }

    private static void PassCredentials(int fd)
    {
        int on = 1;
        if (setsockopt(fd, SolSocket, SoPassCred, &on, sizeof(int)) != 0) throw Failure("setsockopt");
    }

    private static (int[] Descriptors, Caller? Sender) ReadControl(byte* control, int length)
    {
        var descriptors = new List<int>();
        Caller? sender = null;
        for (int at = 0; at + ControlHeader <= length;)
        {
            int size = (int)*(nuint*)(control + at);
            if (size < ControlHeader || at + size > length) break;
            int* data = (int*)(control + at + ControlHeader);
            int level = *(int*)(control + at + 8), type = *(int*)(control + at + 12);
            if (level == SolSocket && type == ScmRights)
                for (int i = 0; i < (size - ControlHeader) / sizeof(int); i++) descriptors.Add(data[i]);
            else if (level == SolSocket && type == ScmCredentials && size >= ControlHeader + CredentialsSize)
                sender = new Caller(data[0], (uint)data[1]);
            at += Align(size);
        }
        return ([.. descriptors], sender);
    }

    /// <summary>Returns once the socket is ready, or has failed: the next call on it tells.</summary>
    private void Wait(short events, TimeSpan timeout)
    {
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            var entry = new PollFd { Fd = _fd, Events = events };
            int wait = timeout == Timeout.InfiniteTimeSpan
                ? -1
                : (int)Math.Ceiling(Left(timeout, started).TotalMilliseconds);
            int ready = poll(&entry, 1, wait);
            if (ready > 0) return;
            if (ready == 0) throw new TimeoutException("the other side did not answer in time");
            int error = Marshal.GetLastPInvokeError();
            if (error != Interrupted) throw Failure("poll", error);
        }
    }

    private static TimeSpan Left(TimeSpan timeout, long started)
    {
        if (timeout == Timeout.InfiniteTimeSpan) return timeout;
        var left = timeout - Stopwatch.GetElapsedTime(started);
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    private static byte[] Address(string path)
    {
        var name = Encoding.UTF8.GetBytes(path);
        if (name.Length > 107) throw new ArgumentException("the socket path is too long", nameof(path));
        var address = new byte[2 + name.Length + 1];
        address[0] = Unix;
        name.CopyTo(address, 2);
        return address;
    }

    private static int Align(int size) => (size + 7) & ~7;

    private static IOException Failure(string call, int? error = null) =>
        new($"{call} failed: {Marshal.GetPInvokeErrorMessage(error ?? Marshal.GetLastPInvokeError())}");

    // The 64-bit Linux layouts.
    [StructLayout(LayoutKind.Sequential)]
    private struct IoVec
    {
        public byte* Base;
        public nuint Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsgHdr
    {
        public void* Name;
        public uint NameLength;
        public IoVec* Parts;
        public nuint PartCount;
        public byte* Control;
        public nuint ControlLength;
        public int Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Returned;
    }

    [DllImport("libc", SetLastError = true)] private static extern int socket(int domain, int type, int protocol);
    [DllImport("libc", SetLastError = true)] private static extern int connect(int fd, byte* address, uint length);
    [DllImport("libc", SetLastError = true)] private static extern int bind(int fd, byte* address, uint length);
    [DllImport("libc", SetLastError = true)] private static extern int listen(int fd, int backlog);
    [DllImport("libc", SetLastError = true)] private static extern int accept4(int fd, void* address, void* length, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int setsockopt(int fd, int level, int name, void* value, uint length);
    [DllImport("libc", SetLastError = true)] private static extern int getsockopt(int fd, int level, int name, void* value, ref uint length);
    [DllImport("libc", SetLastError = true)] private static extern nint sendmsg(int fd, MsgHdr* message, int flags);
    [DllImport("libc", SetLastError = true)] private static extern nint recvmsg(int fd, MsgHdr* message, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int poll(PollFd* entries, nuint count, int timeout);
    [DllImport("libc", SetLastError = true)] private static extern int chmod([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);
    [DllImport("libc")] private static extern int shutdown(int fd, int how);
    [DllImport("libc")] private static extern int close(int fd);
}
