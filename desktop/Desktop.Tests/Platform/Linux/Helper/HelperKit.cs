using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Desktop.Platform.Linux.Helper;
using Desktop.Services.Video;
using Desktop.Tests.Services.Display;
using HelperProtocol;
using ScreenHelper;

namespace Desktop.Tests.Platform.Linux.Helper;

/// <summary>For what needs Linux sockets and /proc. Run the tests in a Linux container to include it.</summary>
public sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux()) Skip = "needs Linux";
    }
}

public sealed class LinuxTheoryAttribute : TheoryAttribute
{
    public LinuxTheoryAttribute()
    {
        if (!OperatingSystem.IsLinux()) Skip = "needs Linux";
    }
}

/// <summary>For what mounts something in a namespace of its own, which many containers forbid.</summary>
public sealed class MountNamespaceFactAttribute : FactAttribute
{
    public MountNamespaceFactAttribute()
    {
        if (!OperatingSystem.IsLinux() || !CanMount()) Skip = "needs Linux and the right to mount";
    }

    private static bool CanMount()
    {
        try
        {
            using var probe = Process.Start("unshare", ["-m", "sh", "-c", "mount --bind /tmp /tmp"]);
            probe.WaitForExit();
            return probe.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>Hands out one buffer, a plain file, for as long as the screen shows something.</summary>
internal sealed class FakePictureSource : IPictureSource
{
    private readonly string _file = Path.GetTempFileName();
    private int _open, _reads;

    public volatile ReplyStatus Status = ReplyStatus.Ok;
    public volatile string Monitor = "eDP-1";
    public volatile int MonitorCount = 1;
    public int Open => Volatile.Read(ref _open);
    public int Reads => Volatile.Read(ref _reads);

    public IPictureSource Start()
    {
        Interlocked.Increment(ref _open);
        return this;
    }

    public (ReplyStatus Status, Picture? Picture) Read()
    {
        Interlocked.Increment(ref _reads);
        if (Status != ReplyStatus.Ok) return (Status, null);
        using var file = File.OpenHandle(_file);
        int descriptor = dup((int)file.DangerousGetHandle());
        return (ReplyStatus.Ok, Pictures.With(descriptor) with { Monitor = Monitor, MonitorCount = MonitorCount });
    }

    void IDisposable.Dispose() => Interlocked.Decrement(ref _open);

    [DllImport("libc")] private static extern int dup(int fd);
}

/// <summary>
/// Stands in for the kernel: hands out a virtual keyboard and mouse, writes down what they report,
/// and releases what they hold when they are closed.
/// </summary>
internal sealed class FakeDevices
{
    private readonly object _sync = new();
    private readonly List<DeviceEvent> _reported = [];
    private readonly HashSet<ushort> _held = [];
    private int _open, _opened;
    private volatile int _servingThread;

    /// <summary>The kernel refuses new devices, and the open ones stop working.</summary>
    public volatile bool Fail;

    /// <summary>How many exist now.</summary>
    public int Open => Volatile.Read(ref _open);
    public int Opened => Volatile.Read(ref _opened);

    /// <summary>The thread of the helper that serves input. The screen has a connection of its own.</summary>
    public int ServingThread => _servingThread;

    public DeviceEvent[] Reported { get { lock (_sync) return [.. _reported]; } }
    public ushort[] Held { get { lock (_sync) return [.. _held.Order()]; } }

    /// <summary>The places the pointer went to.</summary>
    public (int X, int Y)[] Places =>
        [.. Reported.Where(e => e.Type == VirtualInput.AbsoluteType).Chunk(2).Select(p => (p[0].Value, p[1].Value))];

    public void Forget() { lock (_sync) _reported.Clear(); }

    public (IVirtualDevice Keyboard, IVirtualDevice Pointer) Start()
    {
        if (Fail) throw new IOException("opening the device failed");
        _servingThread = Environment.CurrentManagedThreadId;
        return (new Device(this), new Device(this));
    }

    private sealed class Device : IVirtualDevice
    {
        private readonly FakeDevices _owner;
        private readonly HashSet<ushort> _held = [];

        public Device(FakeDevices owner)
        {
            _owner = owner;
            Interlocked.Increment(ref owner._open);
            Interlocked.Increment(ref owner._opened);
        }

        public void Report(params ReadOnlySpan<DeviceEvent> changes)
        {
            if (_owner.Fail) throw new IOException("the device is gone");
            lock (_owner._sync)
                foreach (var change in changes)
                {
                    _owner._reported.Add(change);
                    if (change.Type != VirtualInput.KeyType) continue;
                    if (change.Value == 0)
                    {
                        _held.Remove(change.Code);
                        _owner._held.Remove(change.Code);
                    }
                    else
                    {
                        _held.Add(change.Code);
                        _owner._held.Add(change.Code);
                    }
                }
        }

        public void Dispose()
        {
            lock (_owner._sync) _owner._held.ExceptWith(_held);
            Interlocked.Decrement(ref _owner._open);
        }
    }
}

internal static class Pictures
{
    public static Picture With(params int[] descriptors) => new(4, 3, 128, "eDP-1", 1, [.. descriptors.Select((d, i) => new Layer(
        64, 64, 0x34325241, 0x0200_0000_0000_0001,
        new SourceArea(0, 0, 64 << 16, 64 << 16), new TargetArea(-5 + i, 7, 64, 64), 40000, LayerBlend.Coverage,
        [new BufferPlane(d, 16, 256)]))]);
}

/// <summary>Draws a gray picture, or fails.</summary>
internal sealed class FakeDrawer : ILayerDrawer
{
    public volatile bool Fails;
    public volatile int Opened;

    public ILayerDrawer Start(uint renderNode)
    {
        Opened++;
        return this;
    }

    public ScreenFrame Draw(Picture picture, ScreenFrame? recycled) => Fails
        ? throw new InvalidOperationException("no such format")
        : ScriptedPicture(picture);

    private static ScreenFrame ScriptedPicture(Picture picture)
    {
        var frame = new ScreenFrame(picture.Width, picture.Height, picture.Width * 4);
        Array.Fill(frame.Pixels, (byte)100);
        return frame;
    }

    public void Dispose() { }
}

/// <summary>The real helper program's server on a temporary socket.</summary>
internal sealed class RunningHelper : IDisposable
{
    private readonly HelperServer _server;
    private readonly Thread _thread;

    public RunningHelper(
        string socketPath, Func<Caller, ReplyStatus> check, FakePictureSource source, FakeDevices? devices = null,
        TimeSpan? idleTimeout = null, TimeSpan? logSpacing = null)
    {
        _server = new HelperServer(
            socketPath, check, source.Start, (devices ?? new FakeDevices()).Start, Log.Enqueue, idleTimeout, logSpacing);
        _thread = new Thread(_server.Run) { IsBackground = true };
        _thread.Start();
    }

    public ConcurrentQueue<string> Log { get; } = new();

    public void Dispose()
    {
        _server.Stop();
        _thread.Join();
        _server.Dispose();
    }
}
