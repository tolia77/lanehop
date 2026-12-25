using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Desktop.Native;

/// <summary>
/// File descriptors that travel between programs beside the bytes of a local stream socket, and the
/// pipes that are usually passed that way. The layouts are those of 64-bit Linux. Calls return a
/// negative number on failure and leave the cause in <see cref="LastError"/>.
/// </summary>
internal static unsafe class DescriptorInterop
{
    public const int Interrupted = 4, TryAgain = 11;

    // The kernel passes no more than this at once.
    private const int MaxDescriptors = 253;
    private const int ControlHeader = 16;
    private const int SolSocket = 1, ScmRights = 1;
    private const int MsgCTrunc = 0x8, MsgDontWait = 0x40, MsgNoSignal = 0x4000, MsgCloseOnExec = 0x40000000;
    private const int GetFlags = 3, SetFlags = 4, NonBlocking = 0x800, CloseOnExec = 0x80000;

    public static int LastError => Marshal.GetLastPInvokeError();

    /// <summary>Sends what fits without waiting. The descriptor goes with the first byte and stays open here.</summary>
    public static int Send(int socket, ReadOnlySpan<byte> data, int descriptor)
    {
        const int size = ControlHeader + sizeof(int);
        byte* control = stackalloc byte[ControlHeader + 8];
        new Span<byte>(control, ControlHeader + 8).Clear();
        *(nuint*)control = size;
        *(int*)(control + 8) = SolSocket;
        *(int*)(control + 12) = ScmRights;
        *(int*)(control + ControlHeader) = descriptor;
        fixed (byte* start = data)
        {
            var part = new IoVec { Base = start, Length = (nuint)data.Length };
            var header = new MsgHdr { Parts = &part, PartCount = 1, Control = control, ControlLength = ControlHeader + 8 };
            return (int)sendmsg(socket, &header, MsgDontWait | MsgNoSignal);
        }
    }

    /// <summary>
    /// Takes what is there without waiting, 0 when the other side has hung up. The caller owns the
    /// added descriptors.
    /// </summary>
    /// <param name="complete">False when descriptors were lost.</param>
    public static int Receive(int socket, Span<byte> buffer, Queue<int> descriptors, out bool complete)
    {
        const int controlSize = ControlHeader + MaxDescriptors * sizeof(int) + 4;
        byte* control = stackalloc byte[controlSize];
        fixed (byte* start = buffer)
        {
            var part = new IoVec { Base = start, Length = (nuint)buffer.Length };
            var header = new MsgHdr { Parts = &part, PartCount = 1, Control = control, ControlLength = controlSize };
            int count = (int)recvmsg(socket, &header, MsgDontWait | MsgCloseOnExec);
            complete = count < 0 || (header.Flags & MsgCTrunc) == 0;
            if (count < 0) return count;

            int length = (int)header.ControlLength;
            for (int at = 0; at + ControlHeader <= length;)
            {
                int size = (int)*(nuint*)(control + at);
                if (size < ControlHeader || at + size > length) break;
                if (*(int*)(control + at + 8) == SolSocket && *(int*)(control + at + 12) == ScmRights)
                    for (int i = ControlHeader; i + sizeof(int) <= size; i += sizeof(int))
                        descriptors.Enqueue(*(int*)(control + at + i));
                at += (size + 7) & ~7;
            }
            return count;
        }
    }

    public static bool TryCreatePipe(out int readEnd, out int writeEnd)
    {
        int* ends = stackalloc int[2];
        bool created = pipe2(ends, CloseOnExec) == 0;
        (readEnd, writeEnd) = created ? (ends[0], ends[1]) : (-1, -1);
        return created;
    }

    /// <summary>Makes reading and writing return at once with <see cref="TryAgain"/> instead of waiting.</summary>
    public static bool TryStopBlocking(int descriptor)
    {
        int flags = fcntl(descriptor, GetFlags, 0);
        return flags >= 0 && fcntl(descriptor, SetFlags, flags | NonBlocking) == 0;
    }

    public static int Read(int descriptor, Span<byte> buffer)
    {
        fixed (byte* start = buffer) return (int)read(descriptor, start, (nuint)buffer.Length);
    }

    public static int Write(int descriptor, ReadOnlySpan<byte> data)
    {
        fixed (byte* start = data) return (int)write(descriptor, start, (nuint)data.Length);
    }

    [DllImport("libc", EntryPoint = "close")] public static extern int Close(int descriptor);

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

    [DllImport("libc", SetLastError = true)] private static extern nint sendmsg(int fd, MsgHdr* message, int flags);
    [DllImport("libc", SetLastError = true)] private static extern nint recvmsg(int fd, MsgHdr* message, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int pipe2(int* ends, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int fcntl(int fd, int command, int argument);
    [DllImport("libc", SetLastError = true)] private static extern nint read(int fd, byte* buffer, nuint count);
    [DllImport("libc", SetLastError = true)] private static extern nint write(int fd, byte* buffer, nuint count);
}
