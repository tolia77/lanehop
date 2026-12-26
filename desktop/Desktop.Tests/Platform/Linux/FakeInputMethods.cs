using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;

namespace Desktop.Tests.Platform.Linux;

/// <summary>
/// A made-up IBus on a real local socket. Reads the D-Bus messages as strictly as a real one, and
/// takes over its habits: a program that offered an input method and hangs up leaves the user
/// without any, and without a text field a stand-in is in focus.
/// </summary>
internal sealed class FakeInputMethods : IDisposable
{
    public const string UsersEngine = "libpinyin", OtherEngine = "xkb:ua::ukr";

    private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    private readonly Thread _thread;
    private readonly object _sync = new();
    private readonly List<Client> _clients = [];
    private readonly StringBuilder _typed = new();
    private int _connections;
    private volatile bool _disposed;
    private Client? _provider;
    private string? _providedEngine, _engine = UsersEngine;
    private bool _hasField = true;

    public FakeInputMethods(string socketPath)
    {
        Address = $"unix:path={socketPath}";
        _listener.Bind(new UnixDomainSocketEndPoint(socketPath));
        _listener.Listen(5);
        _thread = new Thread(Accept) { IsBackground = true };
        _thread.Start();
    }

    public string Address { get; }
    public ConcurrentQueue<string> Problems { get; } = new();
    public ConcurrentQueue<int> TextSizes { get; } = new();
    public int Connections => _connections;

    /// <summary>Versions before 1.5.27 do not tell whether a text field is in focus.</summary>
    public bool TellsField { get; set; } = true;
    public volatile bool Silent;
    /// <summary>Called after each text and key with what has arrived so far.</summary>
    public Action<string>? OnTyped { get; set; }

    /// <summary>What the text field has received.</summary>
    public string Typed { get { lock (_sync) return _typed.ToString(); } }

    /// <summary>The active input method, or null without one.</summary>
    public string? Engine
    {
        get { lock (_sync) return _engine; }
        set { lock (_sync) _engine = value; }
    }

    public bool HasField
    {
        get { lock (_sync) return _hasField; }
        set
        {
            lock (_sync)
            {
                _hasField = value;
                if (_engine != null && _engine == _providedEngine) TellFocus(_provider!);
            }
        }
    }

    /// <summary>The service ends.</summary>
    public void HangUp()
    {
        lock (_sync) foreach (var client in _clients) client.Close();
    }

    /// <summary>Whether the input method passes on a key that somebody presses on the device.</summary>
    public async Task<bool> PassesKeyOnAsync()
    {
        Client provider;
        lock (_sync) provider = _provider ?? throw new InvalidOperationException("Nobody offers an input method.");
        return !(bool)(await provider.CallEngineAsync("ProcessKeyEvent", "uuu", 'a', 30u, 0u))[0];
    }

    private void Accept()
    {
        while (!_disposed)
        {
            // Closing a socket that waits in Accept hangs on macOS.
            if (!_listener.Poll(TimeSpan.FromMilliseconds(20), SelectMode.SelectRead)) continue;
            var client = new Client(this, _listener.Accept(), $":1.{Interlocked.Increment(ref _connections)}");
            lock (_sync) _clients.Add(client);
            new Thread(() => Serve(client)) { IsBackground = true }.Start();
        }
    }

    private void Serve(Client client)
    {
        try
        {
            client.Run();
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            // The other side has hung up.
        }
        catch (Exception ex)
        {
            Problems.Enqueue(ex.ToString());
        }
        client.Close();
        lock (_sync)
        {
            _clients.Remove(client);
            if (_provider != client) return;
            _provider = null;
            _providedEngine = _engine = null;
        }
    }

    private void TellFocus(Client provider)
    {
        // The plain message comes first, and says nothing about the field.
        provider.CallEngine("FocusIn", "");
        if (!TellsField) return;
        if (_hasField) provider.CallEngine("FocusInId", "ss", "/org/freedesktop/IBus/InputContext_2", "gnome-shell");
        else provider.CallEngine("FocusInId", "ss", "/org/freedesktop/IBus/InputContext_1", "fake");
    }

    private async Task ActivateAsync(Client client, Message call, string engine)
    {
        Client? provider;
        lock (_sync)
        {
            provider = _provider;
            if (engine != _providedEngine)
            {
                if (engine is not (UsersEngine or OtherEngine))
                {
                    client.Refuse(call, $"Cannot find engine {engine}.");
                    return;
                }
                if (_engine != null && _engine == _providedEngine) provider!.CallEngine("Disable", "");
                _engine = engine;
                client.Answer(call, "");
                return;
            }
        }
        string path = (string)(await provider!.CallAsync(
            "/org/freedesktop/IBus/Factory", "org.freedesktop.IBus.Factory", "CreateEngine", "s", engine))[0];
        provider.EnginePath = path;
        await provider.CallAsync(path, "org.freedesktop.DBus.Properties", "GetAll", "s", Client.EngineInterface);
        if (TellsField)
        {
            var answer = await provider.CallAsync(
                path, "org.freedesktop.DBus.Properties", "Get", "ss", Client.EngineInterface, "FocusId");
            if (answer[0] is not Variant { Value: true }) Problems.Enqueue("does not ask for the text field");
        }
        lock (_sync)
        {
            _engine = engine;
            TellFocus(provider);
            provider.CallEngine("Enable", "");
            client.Answer(call, "");
        }
    }

    private void Receive(Client client, string typed)
    {
        string all;
        lock (_sync)
        {
            if (client != _provider || _engine != _providedEngine || !_hasField)
            {
                Problems.Enqueue("typed without a text field, or while not active");
                return;
            }
            all = _typed.Append(typed).ToString();
        }
        OnTyped?.Invoke(all);
    }

    private void Handle(Client client, Message message)
    {
        switch (message.Member)
        {
            case "Hello":
                client.Answer(message, "s", client.Name);
                break;
            case "AddMatch" or "RemoveMatch":
                client.Answer(message, "");
                break;
            case "NameHasOwner":
                lock (_sync) client.Answer(message, "b", _clients.Any(c => c.Name == (string)message.Body[0]));
                break;
            case "Get" when message.Body is ["org.freedesktop.IBus", "GlobalEngine"]:
                lock (_sync)
                {
                    if (_engine == null) client.Refuse(message, "No global engine.");
                    else
                        client.Answer(message, "v", new Variant("v", new Variant("(sa{sv}ssssssssussssssss)", new object[]
                        {
                            "IBusEngineDesc", Array.Empty<object>(), _engine, "", "", "", "", "", "", "", 0u,
                            "", "", "", "", "", "", "", "",
                        })));
                }
                break;
            case "RegisterComponent":
                var component = ((Variant)message.Body[0]).Read("(sa{sv}ssssssssavav)", "IBusComponent");
                var engine = ((Variant)((object[])component[11]).Single()).Read("(sa{sv}ssssssssussssssss)", "IBusEngineDesc");
                lock (_sync) (_provider, _providedEngine) = (client, (string)engine[2]);
                client.Answer(message, "");
                break;
            case "SetGlobalEngine":
                _ = Task.Run(() => ActivateAsync(client, message, (string)message.Body[0]));
                break;
            case "CommitText" when message.IsSignal && message.Path == client.EnginePath:
                var text = ((Variant)message.Body[0]).Read("(sa{sv}sv)", "IBusText");
                ((Variant)text[3]).Read("(sa{sv}av)", "IBusAttrList");
                TextSizes.Enqueue(Encoding.UTF8.GetByteCount((string)text[2]));
                Receive(client, (string)text[2]);
                break;
            case "ForwardKeyEvent" when message.IsSignal && message.Path == client.EnginePath:
                switch (message.Body)
                {
                    case [0xFF0Du, 28u, 0u]: Receive(client, "\n"); break;
                    case [0xFF09u, 15u, 0u]: Receive(client, "\t"); break;
                    case [0xFF0Du, 28u, 1u << 30] or [0xFF09u, 15u, 1u << 30]: break; // released
                    default: Problems.Enqueue("another key"); break;
                }
                break;
            default:
                Problems.Enqueue($"unexpected message {message.Member}");
                break;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _thread.Join();
        HangUp();
        _listener.Dispose();
    }

    private sealed record Variant(string Signature, object Value)
    {
        public object[] Read(string signature, string name)
        {
            var fields = (object[])Value;
            return Signature == signature && fields[0] is string actual && actual == name
                ? fields
                : throw new InvalidDataException($"not an {name}");
        }
    }

    private sealed record Message(byte Type, uint Serial, uint AnswerTo, string Path, string Member, object[] Body)
    {
        public bool IsSignal => Type == 4;
    }

    private sealed class Client(FakeInputMethods service, Socket socket, string name)
    {
        public const string EngineInterface = "org.freedesktop.IBus.Engine";

        private const byte Call = 1, Return = 2, Error = 3;

        private readonly NetworkStream _stream = new(socket, ownsSocket: true);
        private readonly ConcurrentDictionary<uint, TaskCompletionSource<object[]>> _calls = new();
        private readonly object _writing = new();
        private uint _lastSerial;

        public string Name => name;
        public volatile string? EnginePath;

        public void Close() => _stream.Dispose();

        public void Run()
        {
            LogIn();
            while (true)
            {
                var message = ReadMessage();
                if (message.Type is Return or Error)
                {
                    if (!_calls.TryRemove(message.AnswerTo, out var call)) service.Problems.Enqueue("answers nothing");
                    else if (message.Type == Return) call.SetResult(message.Body);
                    else call.SetException(new InvalidOperationException("refused by the app"));
                }
                else if (!service.Silent) service.Handle(this, message);
            }
        }

        private void LogIn()
        {
            if (_stream.ReadByte() != 0) throw new InvalidDataException("no zero at the start");
            while (true)
            {
                var line = new StringBuilder();
                while (line.Length < 2 || line[^1] != '\n')
                {
                    int next = _stream.ReadByte();
                    if (next < 0) throw new IOException();
                    line.Append((char)next);
                }
                string command = line.ToString().TrimEnd();
                if (command == "BEGIN") return;
                string answer = command.StartsWith("AUTH EXTERNAL") ? "OK 0123456789abcdef0123456789abcdef" : "ERROR";
                _stream.Write(Encoding.ASCII.GetBytes(answer + "\r\n"));
            }
        }

        public void Answer(Message call, string signature, params object[] body) =>
            Send(Return, [new object[] { (byte)5, new Variant("u", call.Serial) }], signature, body);

        public void Refuse(Message call, string text) => Send(
            Error,
            [
                new object[] { (byte)5, new Variant("u", call.Serial) },
                new object[] { (byte)4, new Variant("s", "org.freedesktop.DBus.Error.Failed") },
            ],
            "s", text);

        public Task<object[]> CallEngineAsync(string member, string signature, params object[] body) =>
            CallAsync(EnginePath!, EngineInterface, member, signature, body);

        /// <summary>Without waiting for the answer.</summary>
        public void CallEngine(string member, string signature, params object[] body) =>
            _ = CallEngineAsync(member, signature, body).ContinueWith(
                call => service.Problems.Enqueue($"{member}: {call.Exception!.InnerException!.Message}"),
                TaskContinuationOptions.OnlyOnFaulted);

        public Task<object[]> CallAsync(string path, string interfaceName, string member, string signature, params object[] body)
        {
            var answered = new TaskCompletionSource<object[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                Send(Call,
                    [
                        new object[] { (byte)1, new Variant("o", path) },
                        new object[] { (byte)2, new Variant("s", interfaceName) },
                        new object[] { (byte)3, new Variant("s", member) },
                    ],
                    signature, body.Select(value => value is char c ? (uint)c : value).ToArray(), answered);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // The app is gone; nobody waits for its answer.
            }
            return answered.Task;
        }

        private void Send(byte type, List<object> fields, string signature, params object[] body) =>
            Send(type, fields, signature, body, null);

        private void Send(byte type, List<object> fields, string signature, object[] body, TaskCompletionSource<object[]>? call)
        {
            if (signature != "") fields.Add(new object[] { (byte)8, new Variant("g", signature) });
            var content = new Writer();
            content.WriteAll(signature, body);
            lock (_writing)
            {
                uint serial = ++_lastSerial;
                if (call != null) _calls[serial] = call;
                var message = new Writer();
                message.WriteAll("yyyyuua(yv)",
                    [(byte)'l', type, (byte)0, (byte)1, (uint)content.Bytes.Count, serial, fields.ToArray()]);
                message.Align(8);
                message.Bytes.AddRange(content.Bytes);
                _stream.Write(message.Bytes.ToArray());
            }
        }

        private Message ReadMessage()
        {
            var start = new byte[16];
            _stream.ReadExactly(start);
            if (start[0] != 'l' || start[3] != 1) throw new InvalidDataException("not a message");
            int bodySize = BitConverter.ToInt32(start, 4), fieldsSize = BitConverter.ToInt32(start, 12);
            var header = new byte[(16 + fieldsSize + 7) / 8 * 8];
            start.CopyTo(header, 0);
            _stream.ReadExactly(header.AsSpan(16));
            var body = new byte[bodySize];
            _stream.ReadExactly(body);

            var fields = ((object[])new Reader(header).ReadAll("yyyyuua(yv)")[6]).Cast<object[]>()
                .ToDictionary(field => (byte)field[0], field => ((Variant)field[1]).Value);
            var content = new Reader(body);
            var values = content.ReadAll((string)fields.GetValueOrDefault((byte)8, ""));
            if (!content.IsAtEnd) throw new InvalidDataException("the signature does not fit");
            return new Message(
                start[1], BitConverter.ToUInt32(start, 8), (uint)fields.GetValueOrDefault((byte)5, 0u),
                (string)fields.GetValueOrDefault((byte)1, ""), (string)fields.GetValueOrDefault((byte)3, ""), values);
        }
    }

    // The D-Bus format: an array and a structure are both object[], a dictionary is an array of pairs.

    private static int AlignmentOf(char type) => type switch
    {
        'y' or 'g' or 'v' => 1,
        '(' or '{' => 8,
        _ => 4,
    };

    /// <summary>The length of the first complete type.</summary>
    private static int LengthOf(string signature)
    {
        if (signature[0] == 'a') return 1 + LengthOf(signature[1..]);
        if (signature[0] is not ('(' or '{')) return 1;
        int depth = 0, length = 0;
        do
        {
            if (signature[length] is '(' or '{') depth++;
            if (signature[length] is ')' or '}') depth--;
            length++;
        } while (depth > 0);
        return length;
    }

    private sealed class Reader(byte[] bytes)
    {
        private int _position;

        public bool IsAtEnd => _position == bytes.Length;

        public object[] ReadAll(string signature)
        {
            var values = new List<object>();
            for (; signature != ""; signature = signature[LengthOf(signature)..]) values.Add(Read(signature[..LengthOf(signature)]));
            return [.. values];
        }

        private object Read(string type)
        {
            _position = (_position + AlignmentOf(type[0]) - 1) / AlignmentOf(type[0]) * AlignmentOf(type[0]);
            switch (type[0])
            {
                case 'y': return bytes[_position++];
                case 'u': return ReadWord();
                case 'b': return ReadWord() == 1;
                case 's' or 'o': return ReadText((int)ReadWord());
                case 'g': return ReadText(bytes[_position++]);
                case 'v':
                    string signature = ReadText(bytes[_position++]);
                    return new Variant(signature, Read(signature));
                case '(' or '{': return ReadAll(type[1..^1]);
                case 'a':
                    int size = (int)ReadWord();
                    int alignment = AlignmentOf(type[1]);
                    _position = (_position + alignment - 1) / alignment * alignment;
                    var values = new List<object>();
                    for (int end = _position + size; _position < end;) values.Add(Read(type[1..]));
                    return values.ToArray();
                default: throw new InvalidDataException($"type {type}");
            }
        }

        private uint ReadWord()
        {
            _position += 4;
            return BitConverter.ToUInt32(bytes, _position - 4);
        }

        private string ReadText(int length)
        {
            string text = Encoding.UTF8.GetString(bytes, _position, length);
            if (bytes[_position + length] != 0) throw new InvalidDataException("no zero at the end");
            _position += length + 1;
            return text;
        }
    }

    private sealed class Writer
    {
        public List<byte> Bytes { get; } = [];

        public void WriteAll(string signature, object[] values)
        {
            foreach (object value in values)
            {
                int length = LengthOf(signature);
                Write(signature[..length], value);
                signature = signature[length..];
            }
        }

        public void Align(int size)
        {
            while (Bytes.Count % size != 0) Bytes.Add(0);
        }

        private void Write(string type, object value)
        {
            Align(AlignmentOf(type[0]));
            switch (type[0])
            {
                case 'y': Bytes.Add((byte)value); break;
                case 'u': Bytes.AddRange(BitConverter.GetBytes((uint)value)); break;
                case 'b': Bytes.AddRange(BitConverter.GetBytes((bool)value ? 1u : 0)); break;
                case 's' or 'o':
                    Bytes.AddRange(BitConverter.GetBytes(Encoding.UTF8.GetByteCount((string)value)));
                    WriteText((string)value);
                    break;
                case 'g':
                    Bytes.Add((byte)((string)value).Length);
                    WriteText((string)value);
                    break;
                case 'v':
                    var variant = (Variant)value;
                    Write("g", variant.Signature);
                    Write(variant.Signature, variant.Value);
                    break;
                case '(' or '{': WriteAll(type[1..^1], (object[])value); break;
                case 'a':
                    int sizeAt = Bytes.Count;
                    Bytes.AddRange(new byte[4]);
                    Align(AlignmentOf(type[1]));
                    int start = Bytes.Count;
                    foreach (object item in (object[])value) Write(type[1..], item);
                    var size = BitConverter.GetBytes(Bytes.Count - start);
                    for (int i = 0; i < 4; i++) Bytes[sizeAt + i] = size[i];
                    break;
                default: throw new InvalidDataException($"type {type}");
            }
        }

        private void WriteText(string text)
        {
            Bytes.AddRange(Encoding.UTF8.GetBytes(text));
            Bytes.Add(0);
        }
    }
}
