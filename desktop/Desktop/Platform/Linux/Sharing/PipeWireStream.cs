using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Desktop.Services.Video;
using static Desktop.Platform.Linux.Sharing.PipeWireNative;

namespace Desktop.Platform.Linux.Sharing;

/// <summary>
/// Reads one video stream over PipeWire. Copies every picture on a thread of its own, because the
/// buffer has to go back at once; only the newest one is kept.
/// </summary>
internal sealed unsafe class PipeWireStream : IPictureStream
{
    private readonly object _sync = new();
    private GCHandle _self;
    private nint _loop, _context, _core, _stream;
    private nint* _events;
    private void* _hook;
    private readonly FrameExchange _frames = new();
    private PictureSize? _size;
    private volatile bool _failed, _hasStarted;
    private bool _disposed;

    /// <param name="descriptor">Connection to PipeWire. Taken over, also when this throws.</param>
    /// <param name="node">The stream to read.</param>
    public PipeWireStream(int descriptor, uint node)
    {
        _self = GCHandle.Alloc(this);
        try
        {
            Open(descriptor, node);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public bool Failed => _failed;
    public bool HasStarted => _hasStarted;

    public PictureSize? Size
    {
        get { lock (_sync) return _size; }
    }

    public ScreenFrame? Take(ScreenFrame? recycled) => _frames.Take(recycled);

    private void Open(int descriptor, uint node)
    {
        bool taken = false;
        try
        {
            _loop = Require(pw_thread_loop_new("sharing", 0));
            _context = Require(pw_context_new(pw_thread_loop_get_loop(_loop), 0, 0));
            if (pw_thread_loop_start(_loop) < 0) throw new InvalidOperationException("PipeWire does not start.");
            pw_thread_loop_lock(_loop);
            try
            {
                taken = true; // closed by PipeWire, also when connecting fails
                _core = Require(pw_context_connect_fd(_context, descriptor, 0, 0));
                _stream = Require(pw_stream_new(
                    _core, "sharing", pw_properties_new_string("media.type=Video media.category=Capture media.role=Screen")));
                Listen();
                fixed (byte* formats = PipeWirePods.AcceptedFormats())
                {
                    byte* first = formats;
                    int result = pw_stream_connect(
                        _stream, Input, node, AutoConnect | MapBuffers | DontReconnect, &first, 1);
                    if (result < 0) throw new InvalidOperationException($"PipeWire refuses the stream ({result}).");
                }
            }
            finally
            {
                pw_thread_loop_unlock(_loop);
            }
        }
        finally
        {
            if (!taken) HelperProtocol.HelperSocket.CloseDescriptor(descriptor);
        }
    }

    private void Listen()
    {
        _events = (nint*)NativeMemory.AllocZeroed(EventsSize, (nuint)sizeof(nint));
        *(uint*)_events = EventsVersion;
        _events[StateChanged] = (nint)(delegate* unmanaged[Cdecl]<nint, int, int, nint, void>)&OnStateChanged;
        _events[ParamChanged] = (nint)(delegate* unmanaged[Cdecl]<nint, uint, byte*, void>)&OnParamChanged;
        _events[Process] = (nint)(delegate* unmanaged[Cdecl]<nint, void>)&OnProcess;
        _hook = NativeMemory.AllocZeroed(HookSize);
        pw_stream_add_listener(_stream, _hook, _events, GCHandle.ToIntPtr(_self));
    }

    private static nint Require(nint made) =>
        made != 0 ? made : throw new InvalidOperationException("PipeWire cannot be reached.");

    // Called by PipeWire on its thread. An exception that leaves one of these ends the process.

    private static PipeWireStream Of(nint data) => (PipeWireStream)GCHandle.FromIntPtr(data).Target!;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnStateChanged(nint data, int old, int state, nint error)
    {
        // Below "connecting" there are only "unconnected" and "error".
        if (state <= 0) Of(data)._failed = true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnParamChanged(nint data, uint id, byte* pod)
    {
        if (id != PipeWirePods.FormatParam || pod == null) return;
        var self = Of(data);
        try
        {
            if (PipeWirePods.Read(pod, PipeWirePods.VideoSize) is not var (width, height)) return;
            lock (self._sync) self._size = new PictureSize((int)width, (int)height);
            fixed (byte* buffers = PipeWirePods.AcceptedBuffers(), header = PipeWirePods.WantedHeader())
            {
                byte** both = stackalloc byte*[] { buffers, header };
                pw_stream_update_params(self._stream, both, 2);
            }
        }
        catch
        {
            self._failed = true;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnProcess(nint data)
    {
        var self = Of(data);
        PipeWireNative.Buffer** last = null;
        while (pw_stream_dequeue_buffer(self._stream) is var next && next != null)
        {
            if (last != null) pw_stream_queue_buffer(self._stream, last);
            last = next;
        }
        if (last == null) return;
        try { self.Copy(*last); }
        catch { self._failed = true; }
        pw_stream_queue_buffer(self._stream, last);
    }

    private void Copy(PipeWireNative.Buffer* buffer)
    {
        if (buffer->DataCount == 0) return;
        for (uint i = 0; i < buffer->MetaCount; i++)
        {
            var meta = buffer->Metas[i];
            // The desktop marks buffers that carry no picture this way.
            if (meta.Type == PipeWirePods.HeaderMeta && meta.Content != null
                && (*(uint*)meta.Content & HeaderCorrupted) != 0) return;
        }
        var data = buffer->Datas[0];
        if (data.Memory == null || data.Chunk == null) return;
        var chunk = *data.Chunk;
        if (chunk.Size == 0 || (chunk.Flags & Chunk.Corrupted) != 0) return;

        PictureSize size;
        lock (_sync)
        {
            if (_size is not { } known) return;
            size = known;
        }
        int row = size.Width * 4;
        // A buffer from before a change of the size does not hold the whole picture.
        if (chunk.Stride < row || chunk.Offset + (long)chunk.Stride * (size.Height - 1) + row > data.MaxSize) return;

        var frame = _frames.BeginWriting(size.Width, size.Height, row);
        byte* source = data.Memory + chunk.Offset;
        if (chunk.Stride == row) new ReadOnlySpan<byte>(source, row * size.Height).CopyTo(frame.Pixels);
        else
            for (int y = 0; y < size.Height; y++)
                new ReadOnlySpan<byte>(source + (long)y * chunk.Stride, row).CopyTo(frame.Pixels.AsSpan(y * row));

        _frames.EndWriting();
        _hasStarted = true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_loop != 0)
        {
            pw_thread_loop_lock(_loop);
            if (_stream != 0) pw_stream_destroy(_stream);
            if (_core != 0) pw_core_disconnect(_core);
            pw_thread_loop_unlock(_loop);
            pw_thread_loop_stop(_loop);
            if (_context != 0) pw_context_destroy(_context);
            pw_thread_loop_destroy(_loop);
        }
        NativeMemory.Free(_events);
        NativeMemory.Free(_hook);
        _self.Free();
    }
}
