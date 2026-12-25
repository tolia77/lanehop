using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

/// <summary>Reads one PipeWire video node into memory and measures how long that takes.</summary>
internal sealed unsafe class PictureStream : IDisposable
{
    private readonly object _sync = new();
    private readonly List<double> _copyMs = [], _ageMs = [], _gapMs = [];
    private GCHandle _self;
    private IntPtr _loop, _context, _core, _stream;
    private IntPtr* _events;
    private byte* _hook;
    private byte[] _picture = [];
    private long _lastAt;
    private int _pictures, _empty;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public uint Format { get; private set; }
    public uint DataType { get; private set; }
    public string State { get; private set; } = "new";
    public string? Error { get; private set; }
    public int Pictures => Volatile.Read(ref _pictures);
    public int Empty => Volatile.Read(ref _empty);

    /// <param name="remote">Descriptor from the portal, which is used up; null for the user's own PipeWire.</param>
    public PictureStream(int? remote, uint node)
    {
        pw_init(0, 0);
        _self = GCHandle.Alloc(this);
        _loop = Check(pw_thread_loop_new("sharing", 0), "loop");
        _context = Check(pw_context_new(pw_thread_loop_get_loop(_loop), 0, 0), "context");
        if (pw_thread_loop_start(_loop) < 0) throw new InvalidOperationException("The PipeWire loop does not start.");
        pw_thread_loop_lock(_loop);
        try
        {
            _core = Check(remote is { } fd ? pw_context_connect_fd(_context, fd, 0, 0) : pw_context_connect(_context, 0, 0), "connection");
            _stream = Check(pw_stream_new(_core, "sharing",
                pw_properties_new_string("media.type=Video media.category=Capture media.role=Screen")), "stream");
            _events = (IntPtr*)NativeMemory.AllocZeroed(96);
            *(uint*)_events = 2;
            _events[2] = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, int, int, IntPtr, void>)&OnState;
            _events[5] = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, uint, IntPtr, void>)&OnParam;
            _events[8] = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, void>)&OnProcess;
            _hook = (byte*)NativeMemory.AllocZeroed(48);
            pw_stream_add_listener(_stream, _hook, _events, GCHandle.ToIntPtr(_self));
            fixed (byte* format = Pod.EnumFormat())
            {
                byte* first = format;
                int result = pw_stream_connect(_stream, 0, node, 1 | 4 | 128, &first, 1);
                if (result < 0) throw new InvalidOperationException($"The stream does not connect: {result}.");
            }
        }
        finally
        {
            pw_thread_loop_unlock(_loop);
        }
    }

    public static string Version() => Marshal.PtrToStringUTF8(pw_get_library_version()) ?? "?";

    /// <summary>The last picture as BGRA without gaps between the rows.</summary>
    public byte[] Copy()
    {
        lock (_sync) return [.. _picture];
    }

    /// <summary>Median, 95th percentile and maximum of everything since the last call.</summary>
    public string Measurements()
    {
        lock (_sync)
        {
            string text = $"pictures {_gapMs.Count}; copy {Spread(_copyMs)}; age on arrival {Spread(_ageMs)}; gap {Spread(_gapMs)} (ms: median/95%/max)";
            _copyMs.Clear();
            _ageMs.Clear();
            _gapMs.Clear();
            return text;
        }
    }

    private static string Spread(List<double> values)
    {
        if (values.Count == 0) return "-";
        var sorted = values.Order().ToList();
        return $"{sorted[sorted.Count / 2]:0.0}/{sorted[(int)(sorted.Count * 0.95)]:0.0}/{sorted[^1]:0.0}";
    }

    private static PictureStream Of(IntPtr data) => (PictureStream)GCHandle.FromIntPtr(data).Target!;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnState(IntPtr data, int old, int state, IntPtr error)
    {
        var self = Of(data);
        self.State = state switch { -1 => "error", 0 => "unconnected", 1 => "connecting", 2 => "paused", 3 => "streaming", _ => $"{state}" };
        if (error != 0) self.Error = Marshal.PtrToStringUTF8(error);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnParam(IntPtr data, uint id, IntPtr pod)
    {
        if (id != 4 || pod == 0) return;
        var self = Of(data);
        var format = Pod.Read((byte*)pod);
        lock (self._sync)
        {
            if (format.TryGetValue(0x20003, out var size)) (self.Width, self.Height) = ((int)size[0], (int)size[1]);
            if (format.TryGetValue(0x20001, out var kind)) self.Format = kind[0];
        }
        fixed (byte* buffers = Pod.Buffers(), header = Pod.HeaderMeta())
        {
            byte** both = stackalloc byte*[2] { buffers, header };
            pw_stream_update_params(self._stream, both, 2);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnProcess(IntPtr data)
    {
        var self = Of(data);
        IntPtr* last = null;
        while (pw_stream_dequeue_buffer(self._stream) is var next && next != null)
        {
            if (last != null) pw_stream_queue_buffer(self._stream, last);
            last = next;
        }
        if (last == null) return;
        self.Take((byte*)last[0]);
        pw_stream_queue_buffer(self._stream, last);
    }

    private void Take(byte* buffer)
    {
        long started = Stopwatch.GetTimestamp();
        uint metas = *(uint*)buffer, datas = *(uint*)(buffer + 4);
        byte* meta = *(byte**)(buffer + 8), data = *(byte**)(buffer + 16);
        long pts = 0;
        bool corrupted = datas == 0;
        for (uint i = 0; i < metas; i++, meta += 16)
        {
            if (*(uint*)meta != 1) continue;
            byte* header = *(byte**)(meta + 8);
            corrupted |= (*(uint*)header & 2) != 0;
            pts = *(long*)(header + 8);
        }
        if (!corrupted)
        {
            DataType = *(uint*)data;
            byte* pixels = *(byte**)(data + 24);
            uint* chunk = *(uint**)(data + 32);
            int stride = (int)chunk[2];
            corrupted = pixels == null || chunk[1] == 0 || (chunk[3] & 1) != 0
                || stride < Width * 4 || chunk[0] + (long)stride * Height > *(uint*)(data + 20);
            if (!corrupted)
                lock (_sync)
                {
                    int row = Width * 4;
                    if (_picture.Length != row * Height) _picture = new byte[row * Height];
                    for (int y = 0; y < Height; y++)
                        new ReadOnlySpan<byte>(pixels + chunk[0] + (long)y * stride, row).CopyTo(_picture.AsSpan(y * row));
                    // Both clocks are CLOCK_MONOTONIC in nanoseconds on Linux.
                    long now = Stopwatch.GetTimestamp();
                    _copyMs.Add((now - started) / 1e6);
                    if (pts > 0) _ageMs.Add((started - pts) / 1e6);
                    if (_lastAt > 0) _gapMs.Add((started - _lastAt) / 1e6);
                    _lastAt = started;
                }
        }
        if (corrupted) Interlocked.Increment(ref _empty);
        else Interlocked.Increment(ref _pictures);
    }

    public void Dispose()
    {
        if (_loop == 0) return;
        pw_thread_loop_lock(_loop);
        if (_stream != 0) pw_stream_destroy(_stream);
        if (_core != 0) pw_core_disconnect(_core);
        pw_thread_loop_unlock(_loop);
        pw_thread_loop_stop(_loop);
        pw_context_destroy(_context);
        pw_thread_loop_destroy(_loop);
        _loop = 0;
        NativeMemory.Free(_events);
        NativeMemory.Free(_hook);
        _self.Free();
    }

    private static IntPtr Check(IntPtr value, string what) =>
        value != 0 ? value : throw new InvalidOperationException($"PipeWire gives no {what} (errno {Marshal.GetLastPInvokeError()}).");

    private const string Lib = "libpipewire-0.3.so.0";
    [DllImport(Lib)] private static extern void pw_init(IntPtr argc, IntPtr argv);
    [DllImport(Lib)] private static extern IntPtr pw_get_library_version();
    [DllImport(Lib)] private static extern IntPtr pw_thread_loop_new(string name, IntPtr props);
    [DllImport(Lib)] private static extern IntPtr pw_thread_loop_get_loop(IntPtr loop);
    [DllImport(Lib)] private static extern int pw_thread_loop_start(IntPtr loop);
    [DllImport(Lib)] private static extern void pw_thread_loop_stop(IntPtr loop);
    [DllImport(Lib)] private static extern void pw_thread_loop_lock(IntPtr loop);
    [DllImport(Lib)] private static extern void pw_thread_loop_unlock(IntPtr loop);
    [DllImport(Lib)] private static extern void pw_thread_loop_destroy(IntPtr loop);
    [DllImport(Lib, SetLastError = true)] private static extern IntPtr pw_context_new(IntPtr loop, IntPtr props, nuint size);
    [DllImport(Lib, SetLastError = true)] private static extern IntPtr pw_context_connect(IntPtr context, IntPtr props, nuint size);
    [DllImport(Lib, SetLastError = true)] private static extern IntPtr pw_context_connect_fd(IntPtr context, int fd, IntPtr props, nuint size);
    [DllImport(Lib)] private static extern void pw_context_destroy(IntPtr context);
    [DllImport(Lib)] private static extern int pw_core_disconnect(IntPtr core);
    [DllImport(Lib)] private static extern IntPtr pw_properties_new_string(string props);
    [DllImport(Lib, SetLastError = true)] private static extern IntPtr pw_stream_new(IntPtr core, string name, IntPtr props);
    [DllImport(Lib)] private static extern void pw_stream_add_listener(IntPtr stream, byte* hook, IntPtr* events, IntPtr data);
    [DllImport(Lib)] private static extern int pw_stream_connect(IntPtr stream, int direction, uint target, uint flags, byte** formats, uint count);
    [DllImport(Lib)] private static extern int pw_stream_update_params(IntPtr stream, byte** formats, uint count);
    [DllImport(Lib)] private static extern IntPtr* pw_stream_dequeue_buffer(IntPtr stream);
    [DllImport(Lib)] private static extern int pw_stream_queue_buffer(IntPtr stream, IntPtr* buffer);
    [DllImport(Lib)] private static extern void pw_stream_destroy(IntPtr stream);
}
