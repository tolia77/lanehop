using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using Desktop.Native;

namespace Desktop.Tests.Platform.Linux;

/// <summary>
/// A made-up desktop on a real local socket, with the interface for clipboard managers. The other
/// programs are part of it: <see cref="Copy"/> and <see cref="Paste"/>. Behaves as KWin 6.8 does,
/// including its second "cancelled", and counts whatever the client gets wrong as a problem.
/// </summary>
internal sealed class FakeClipboardDesktop : IDisposable
{
    private const uint ManagerName = 7, SeatName = 12, FirstServerId = 0xFF000000;

    private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    private readonly object _gate = new();
    private readonly Thread _thread;
    private volatile Connection? _connection;
    private volatile bool _disposed;
    private Program? _owner;

    /// <summary>What another program has copied. Send gets the asked type and the pipe, which it has to close.</summary>
    private sealed record Program(string[] Types, Action<string, int> Send);

    public FakeClipboardDesktop(string socketPath)
    {
        _listener.Bind(new UnixDomainSocketEndPoint(socketPath));
        _listener.Listen(5);
        _thread = new Thread(Accept) { IsBackground = true };
        _thread.Start();
    }

    /// <summary>Null for a desktop without it.</summary>
    public string? Interface { get; set; } = "ext_data_control_manager_v1";
    public volatile bool Silent;
    /// <summary>Deliver events one byte at a time.</summary>
    public bool Split { get; set; }
    /// <summary>Called when a new text of the client arrives, before it becomes the current one.</summary>
    public Action? BeforeSelection { get; set; }
    public ConcurrentQueue<string> Problems { get; } = new();
    public ConcurrentQueue<string> AskedTypes { get; } = new();

    public int LiveOffers { get { lock (_gate) return _connection!.Offers.Count; } }
    public int LiveSources { get { lock (_gate) return _connection!.Sources.Count; } }

    /// <summary>The types that the client offers now, or null when it does not own the clipboard.</summary>
    public string[]? ClientTypes
    {
        get
        {
            lock (_gate)
                return _connection is { Current: { } id } client ? [.. client.Sources[id]] : null;
        }
    }

    // Other programs

    public void Copy(string text, params string[] types) =>
        Copy(types.Length > 0 ? types : ["text/plain;charset=utf-8", "UTF8_STRING"], (_, pipe) => WriteAll(pipe, text));

    public void Copy(string[] types, Action<string, int> send)
    {
        lock (_gate)
        {
            _owner = new Program(types, send);
            _connection?.CancelCurrent();
            _connection?.TellSelection();
        }
    }

    public void SelectWithMiddleClick()
    {
        lock (_gate) _connection!.Tell(_connection.NewOffer(["text/plain"]), opcode: 3);
    }

    public void Empty()
    {
        lock (_gate)
        {
            _owner = null;
            _connection!.TellSelection();
        }
    }

    /// <summary>Asks the client for its text. The caller closes the pipe.</summary>
    public int StartPaste(string type)
    {
        if (!DescriptorInterop.TryCreatePipe(out int readEnd, out int writeEnd)) throw new IOException("no pipe");
        lock (_gate) _connection!.AskForText(type, writeEnd);
        DescriptorInterop.Close(writeEnd);
        return readEnd;
    }

    public string Paste(string type = "text/plain;charset=utf-8")
    {
        int pipe = StartPaste(type);
        var text = ReadAll(pipe);
        DescriptorInterop.Close(pipe);
        return text;
    }

    public void HangUp() => _connection!.HangUp();

    public void EndAccess()
    {
        lock (_gate) _connection!.Tell([], opcode: 2);
    }

    /// <summary>Waits as long as the other side does; the end of the test ends that too.</summary>
    public static string ReadAll(int pipe)
    {
        var data = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (DescriptorInterop.Read(pipe, buffer) is > 0 and var count) data.Write(buffer, 0, count);
        return Encoding.UTF8.GetString(data.ToArray());
    }

    /// <summary>On a thread of its own, since a pipe takes little at once.</summary>
    public static void WriteAll(int pipe, string text) => Task.Run(() =>
    {
        var data = Encoding.UTF8.GetBytes(text);
        for (int sent = 0; sent < data.Length;)
        {
            int count = DescriptorInterop.Write(pipe, data.AsSpan(sent));
            if (count < 0) break;
            sent += count;
        }
        DescriptorInterop.Close(pipe);
    });

    private void Accept()
    {
        while (!_disposed)
        {
            // Closing a socket that waits in Accept hangs on macOS.
            if (!_listener.Poll(TimeSpan.FromMilliseconds(20), SelectMode.SelectRead)) continue;
            var connection = new Connection(this, _listener.Accept());
            lock (_gate) _connection = connection;
            new Thread(() =>
            {
                try { connection.Run(); }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { } // it has hung up
                catch (Exception ex) { Problems.Enqueue(ex.ToString()); }
                finally { connection.HangUp(); }
            }) { IsBackground = true }.Start();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _thread.Join();
        _connection?.HangUp();
        _listener.Dispose();
    }

    private sealed class Connection(FakeClipboardDesktop desktop, Socket client)
    {
        private readonly Queue<int> _descriptors = new();
        private readonly List<byte> _received = [];
        private uint _lastId = 1, _lastOffer = FirstServerId - 1, _registry, _seat, _manager, _device;

        public Dictionary<uint, Program?> Offers { get; } = [];
        public Dictionary<uint, List<string>> Sources { get; } = [];
        public uint? Current { get; private set; }

        public void HangUp()
        {
            try { client.Shutdown(SocketShutdown.Both); }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
        }

        public void Run()
        {
            var buffer = new byte[4096];
            while (true)
            {
                int count;
                if (OperatingSystem.IsLinux())
                {
                    if (!client.Poll(-1, SelectMode.SelectRead)) continue;
                    count = DescriptorInterop.Receive((int)client.Handle, buffer, _descriptors, out _);
                }
                else count = client.Receive(buffer);
                if (count <= 0) return;
                _received.AddRange(buffer.AsSpan(0, count));
                while (_received.Count >= 8)
                {
                    var header = _received.GetRange(0, 8).ToArray();
                    int size = (int)(Word(header, 1) >> 16);
                    if (_received.Count < size) break;
                    var arguments = _received.GetRange(8, size - 8).ToArray();
                    _received.RemoveRange(0, size);
                    if (!desktop.Silent) lock (desktop._gate) Handle(Word(header, 0), (int)(Word(header, 1) & 0xFFFF), arguments);
                }
            }
        }

        private void Handle(uint target, int opcode, byte[] arguments)
        {
            switch (opcode)
            {
                case 0 when target == 1:
                    uint callback = NewId(Word(arguments, 0));
                    Answer(callback, 0, Bytes(1));
                    break;
                case 1 when target == 1:
                    _registry = NewId(Word(arguments, 0));
                    AnswerGlobal(1, "wl_compositor", 6);
                    if (desktop.Interface is { } name) AnswerGlobal(ManagerName, name, 1);
                    AnswerGlobal(SeatName, "wl_seat", 9);
                    break;
                case 0 when target == _registry:
                    uint id = NewId(Word(arguments, arguments.Length / 4 - 1));
                    if (Word(arguments, 0) == ManagerName) _manager = id;
                    else if (Word(arguments, 0) == SeatName) Answer(_seat = id, 0, Bytes(3));
                    else desktop.Problems.Enqueue("bound something else");
                    break;
                case 0 when target == _manager:
                    Sources[NewId(Word(arguments, 0))] = [];
                    break;
                case 1 when target == _manager:
                    _device = NewId(Word(arguments, 0));
                    if (Word(arguments, 1) != _seat) desktop.Problems.Enqueue("not the seat");
                    TellSelection(); // a new client learns at once what is there
                    break;
                case 0 when target == _device:
                    SetSelection(Word(arguments, 0));
                    break;
                case 0 when Sources.ContainsKey(target):
                    Sources[target].Add(ReadText(arguments));
                    break;
                case 1 when Sources.Remove(target):
                    if (Current == target)
                    {
                        desktop.Problems.Enqueue("destroyed its current text");
                        Current = null;
                    }
                    break;
                case 0 when Offers.TryGetValue(target, out var program):
                    int pipe = _descriptors.Dequeue();
                    var type = ReadText(arguments);
                    desktop.AskedTypes.Enqueue(type);
                    if (program is not null && program == desktop._owner) program.Send(type, pipe);
                    else DescriptorInterop.Close(pipe);
                    break;
                case 1 when Offers.Remove(target):
                    break;
                default:
                    desktop.Problems.Enqueue($"unexpected request {opcode} for {target}");
                    break;
            }
        }

        private void SetSelection(uint source)
        {
            desktop.BeforeSelection?.Invoke();
            CancelCurrent();
            desktop._owner = null;
            Current = source;
            TellSelection();
        }

        public void CancelCurrent()
        {
            if (Current is not { } old) return;
            Current = null;
            Answer(old, 1, []);
            Answer(old, 1, []);
        }

        public void TellSelection()
        {
            if (_device == 0) return;
            var types = Current is { } source ? [.. Sources[source]] : desktop._owner?.Types;
            Tell(types is null ? Bytes(0) : NewOffer(types), opcode: 1);
        }

        public byte[] NewOffer(string[] types)
        {
            uint offer = ++_lastOffer;
            Offers[offer] = desktop._owner;
            Tell(Bytes(offer), opcode: 0);
            foreach (var type in types) Answer(offer, 0, Text(type));
            return Bytes(offer);
        }

        public void Tell(byte[] arguments, uint opcode) => Answer(_device, opcode, arguments);

        public void AskForText(string type, int pipe) => Answer(Current!.Value, 0, Text(type), pipe);

        private uint NewId(uint id)
        {
            if (id != ++_lastId) desktop.Problems.Enqueue("ids with a gap");
            return id;
        }

        private void AnswerGlobal(uint name, string interfaceName, uint version) =>
            Answer(_registry, 0, [.. Bytes(name), .. Text(interfaceName), .. Bytes(version)]);

        private void Answer(uint sender, uint opcode, byte[] arguments, int? descriptor = null)
        {
            if (desktop.Silent) return;
            byte[] bytes = [.. Bytes(sender), .. Bytes((uint)(8 + arguments.Length) << 16 | opcode), .. arguments];
            int sent = 0;
            if (descriptor is { } pipe) sent = DescriptorInterop.Send((int)client.Handle, bytes.AsSpan(0, 1), pipe);
            int step = desktop.Split ? 1 : bytes.Length;
            try
            {
                for (int i = sent; i < bytes.Length; i += step) client.Send(bytes.AsSpan(i, Math.Min(step, bytes.Length - i)));
            }
            catch (SocketException) { } // it has hung up
        }

        private static uint Word(byte[] bytes, int index) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4 * index));

        private static byte[] Bytes(uint value) => BitConverter.GetBytes(value);

        private static string ReadText(byte[] arguments) => Encoding.UTF8.GetString(arguments, 4, (int)Word(arguments, 0) - 1);

        private static byte[] Text(string value)
        {
            var text = Encoding.UTF8.GetBytes(value + "\0");
            return [.. Bytes((uint)text.Length), .. text, .. new byte[(4 - text.Length % 4) % 4]];
        }
    }
}
