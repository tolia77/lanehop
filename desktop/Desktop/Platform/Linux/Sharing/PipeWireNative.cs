using System;
using System.Runtime.InteropServices;

namespace Desktop.Platform.Linux.Sharing;

/// <summary>The calls of libpipewire that reading one stream needs. The library is loaded on first use.</summary>
internal static unsafe class PipeWireNative
{
    private const string Library = "libpipewire-0.3.so.0";

    private static readonly Lazy<bool> Loaded = new(() =>
    {
        if (!NativeLibrary.TryLoad(Library, out _)) return false;
        pw_init(0, 0);
        return true;
    });

    /// <summary>Whether the library is there and ready. Has to be asked before any other call.</summary>
    public static bool IsAvailable => Loaded.Value;

    // Flags of pw_stream_connect: connect to the target, map the buffers, and end with the target.
    public const uint AutoConnect = 1, MapBuffers = 4, DontReconnect = 128;
    public const int Input = 0;

    // Places in struct pw_stream_events, version 2, counted in pointers.
    public const int EventsSize = 12, StateChanged = 2, ParamChanged = 5, Process = 8;
    public const uint EventsVersion = 2;

    /// <summary>Bytes of struct spa_hook.</summary>
    public const int HookSize = 48;

    [StructLayout(LayoutKind.Sequential)]
    public struct Buffer
    {
        public uint MetaCount, DataCount;
        public Meta* Metas;
        public Data* Datas;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Meta
    {
        public uint Type, Size;
        public void* Content;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Data
    {
        public uint Type, Flags;
        public long Descriptor;
        public uint MapOffset, MaxSize;
        public byte* Memory;
        public Chunk* Chunk;
    }

    /// <summary>The part of the memory that is filled.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Chunk
    {
        public const int Corrupted = 1;
        public uint Offset, Size;
        public int Stride, Flags;
    }

    /// <summary>Flag at the start of a header that says the buffer holds no picture.</summary>
    public const uint HeaderCorrupted = 2;

    [DllImport(Library)] private static extern void pw_init(nint argc, nint argv);
    [DllImport(Library)] public static extern nint pw_thread_loop_new([MarshalAs(UnmanagedType.LPUTF8Str)] string name, nint props);
    [DllImport(Library)] public static extern nint pw_thread_loop_get_loop(nint loop);
    [DllImport(Library)] public static extern int pw_thread_loop_start(nint loop);
    [DllImport(Library)] public static extern void pw_thread_loop_stop(nint loop);
    [DllImport(Library)] public static extern void pw_thread_loop_lock(nint loop);
    [DllImport(Library)] public static extern void pw_thread_loop_unlock(nint loop);
    [DllImport(Library)] public static extern void pw_thread_loop_destroy(nint loop);
    [DllImport(Library)] public static extern nint pw_context_new(nint loop, nint props, nuint userDataSize);
    [DllImport(Library)] public static extern nint pw_context_connect_fd(nint context, int fd, nint props, nuint userDataSize);
    [DllImport(Library)] public static extern void pw_context_destroy(nint context);
    [DllImport(Library)] public static extern int pw_core_disconnect(nint core);
    [DllImport(Library)] public static extern nint pw_properties_new_string([MarshalAs(UnmanagedType.LPUTF8Str)] string props);
    [DllImport(Library)] public static extern nint pw_stream_new(nint core, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, nint props);
    [DllImport(Library)] public static extern void pw_stream_add_listener(nint stream, void* hook, nint* events, nint data);
    [DllImport(Library)] public static extern int pw_stream_connect(nint stream, int direction, uint target, uint flags, byte** formats, uint count);
    [DllImport(Library)] public static extern int pw_stream_update_params(nint stream, byte** parameters, uint count);

    /// <summary>The first field of the result points to the <see cref="Buffer"/>.</summary>
    [DllImport(Library)] public static extern Buffer** pw_stream_dequeue_buffer(nint stream);
    [DllImport(Library)] public static extern int pw_stream_queue_buffer(nint stream, Buffer** buffer);
    [DllImport(Library)] public static extern void pw_stream_destroy(nint stream);
}
