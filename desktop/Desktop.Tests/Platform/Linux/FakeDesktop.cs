using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace Desktop.Tests.Platform.Linux;

internal enum Delivery
{
    /// <summary>Everything that is ready goes out at once.</summary>
    Joined,

    /// <summary>One byte at a time.</summary>
    Split,
}

/// <summary>
/// A made-up desktop on a real local socket, with KWin's interfaces for typing and for the state of
/// Caps Lock. Checks the requests as strictly as a real one: anything unexpected is a problem.
/// </summary>
internal sealed class FakeDesktop : IDisposable
{
    private const uint EnterKeysym = 0xFF0D, TabKeysym = 0xFF09;

    private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    private readonly ConcurrentQueue<uint> _pressed = new();
    private readonly Thread _thread;
    private int _connections, _capsLockPresses;
    private volatile bool _disposed;

    public FakeDesktop(string socketPath)
    {
        _listener.Bind(new UnixDomainSocketEndPoint(socketPath));
        _listener.Listen(5);
        _thread = new Thread(Accept) { IsBackground = true };
        _thread.Start();
    }

    /// <summary>The version of the typing interface, or null without it.</summary>
    public uint? TypingVersion { get; set; } = 6;
    public bool TellsState { get; set; } = true;
    public Delivery Delivery { get; set; }
    public volatile bool CapsLock;
    /// <summary>Caps Lock's key does something else in the active layout, unless Shift is held.</summary>
    public bool CapsLockIsRemapped { get; set; }
    /// <summary>No key changes Caps Lock.</summary>
    public bool CapsLockIsStuck { get; set; }
    /// <summary>Called before each press of Caps Lock's key takes effect, with the number of presses so far.</summary>
    public Func<int, Reaction>? OnCapsLock { get; set; }
    /// <summary>Called after each typed character with the number of characters so far.</summary>
    public Func<int, Reaction>? OnTyped { get; set; }
    public volatile bool Silent;
    /// <summary>Gets the X11 keycode of every key press that is not Shift or Caps Lock.</summary>
    public Action<int>? OnOtherKey { get; set; }

    public int Connections => _connections;
    public ConcurrentQueue<string> Problems { get; } = new();

    /// <summary>What an application in front would have received. Caps Lock swaps the case, as in KWin.</summary>
    public string Typed => string.Concat(_pressed.Select(Character));

    public IReadOnlyList<uint> Keysyms => [.. _pressed];

    public static string Character(uint keysym) => char.ConvertFromUtf32(keysym switch
    {
        EnterKeysym => '\n',
        TabKeysym => '\t',
        < 0x100 => (int)keysym,
        < 0x01000000 => (int)xkb_keysym_to_utf32(keysym), // only comes from the same library
        _ => (int)keysym - 0x01000000,
    });

    [DllImport("libxkbcommon.so.0")] private static extern uint xkb_keysym_to_utf32(uint keysym);

    internal enum Reaction { Answer, HangUp, Refuse, FallSilent }

    private void Accept()
    {
        while (!_disposed)
        {
            // Closing a socket that waits in Accept hangs on macOS.
            if (!_listener.Poll(TimeSpan.FromMilliseconds(20), SelectMode.SelectRead)) continue;
            var client = _listener.Accept();
            Interlocked.Increment(ref _connections);
            new Thread(() => Serve(client)) { IsBackground = true }.Start();
        }
    }

    private void Serve(Socket client)
    {
        try
        {
            using (client) new Connection(this, client).Run();
        }
        catch (Exception ex) when (ex is SocketException)
        {
            // The other side has hung up.
        }
        catch (Exception ex)
        {
            Problems.Enqueue(ex.ToString());
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _thread.Join();
        _listener.Dispose();
    }

    private sealed class Connection(FakeDesktop desktop, Socket client)
    {
        private const uint TypingName = 7, StateName = 9;

        private readonly List<byte> _answers = [];
        private uint _lastId = 1, _registry, _typing, _state;
        private uint? _held;
        private bool _authenticated, _shift;
        private int _typed;

        public void Run()
        {
            var header = new byte[8];
            while (ReadFully(header))
            {
                uint target = Word(header, 0), sizeAndOpcode = Word(header, 1);
                var arguments = new byte[(sizeAndOpcode >> 16) - 8];
                if (!ReadFully(arguments)) return;
                if (desktop.Silent) continue;
                if (!Handle(target, (int)(sizeAndOpcode & 0xFFFF), arguments)) return;
            }
        }

        private bool Handle(uint target, int opcode, byte[] arguments)
        {
            switch (opcode)
            {
                case 0 when target == 1:
                    uint callback = NewId(Word(arguments, 0));
                    Answer(callback, 0, Bytes(1));
                    Answer(1, 1, Bytes(callback)); // the id is free again
                    Flush();
                    return true;
                case 1 when target == 1:
                    _registry = NewId(Word(arguments, 0));
                    AnswerGlobal(1, "wl_compositor", 6);
                    if (desktop.TypingVersion is { } version) AnswerGlobal(TypingName, "org_kde_kwin_fake_input", version);
                    if (desktop.TellsState) AnswerGlobal(StateName, "org_kde_kwin_keystate", 5);
                    AnswerGlobal(12, "wl_seat", 9);
                    return true;
                case 0 when target == _registry:
                    uint id = NewId(Word(arguments, arguments.Length / 4 - 1));
                    var name = Encoding.UTF8.GetString(arguments, 8, (int)Word(arguments, 1) - 1);
                    if (Word(arguments, 0) == TypingName && name == "org_kde_kwin_fake_input") _typing = id;
                    else if (Word(arguments, 0) == StateName && name == "org_kde_kwin_keystate") _state = id;
                    else desktop.Problems.Enqueue("bound something else");
                    return true;
                case 0 when target == _typing:
                    _authenticated = true;
                    return true;
                case 0 when target == _state:
                    AnswerState();
                    return true;
                case 10 or 12 when target == _typing && _authenticated:
                    return Key(opcode == 12, Word(arguments, 0), Word(arguments, 1) == 1);
                default:
                    desktop.Problems.Enqueue($"unexpected request {opcode}");
                    return false;
            }
        }

        private bool Key(bool isKeysym, uint key, bool pressed)
        {
            if (!isKeysym && key == 42)
            {
                if (pressed == _shift) desktop.Problems.Enqueue("Shift not pressed and released in turn");
                _shift = pressed;
                return true;
            }
            if (pressed != _held is null || (!pressed && _held != key)) desktop.Problems.Enqueue("not pressed and released in turn");
            _held = pressed ? key : null;
            if (!pressed) return true;
            if (!isKeysym && key != 58 && desktop.OnOtherKey is { } receive)
            {
                receive((int)key + 8);
                return React(desktop.OnTyped?.Invoke(++_typed), key) ?? true;
            }
            if (!isKeysym)
            {
                if (key != 58) desktop.Problems.Enqueue("a key other than Caps Lock");
                if (React(desktop.OnCapsLock?.Invoke(++desktop._capsLockPresses), key) is { } goesOn) return goesOn;
                if (desktop.CapsLockIsRemapped && !_shift) desktop.Problems.Enqueue("the remapped key did something else");
                else if (!desktop.CapsLockIsStuck) desktop.CapsLock = !desktop.CapsLock;
                if (_state != 0) AnswerState(); // every bound client is told
                return true;
            }

            if (_shift) desktop.Problems.Enqueue("typed with Shift held");
            if (desktop.CapsLock && key < 0x80 && char.IsAsciiLetter((char)key)) key ^= 0x20;
            desktop._pressed.Enqueue(key);
            return React(desktop.OnTyped?.Invoke(++_typed), key) ?? true;
        }

        /// <summary>Whether the connection goes on, or null when nothing special happens.</summary>
        private bool? React(Reaction? reaction, uint key)
        {
            switch (reaction)
            {
                case Reaction.HangUp:
                    return false;
                case Reaction.FallSilent:
                    desktop.Silent = true;
                    return true;
                case Reaction.Refuse:
                    Answer(1, 0, [.. Bytes(_typing), .. Bytes(3), .. Text($"invalid keysym {key}")]);
                    Flush();
                    return false;
                default:
                    return null;
            }
        }

        private uint NewId(uint id)
        {
            if (id != ++_lastId) desktop.Problems.Enqueue("ids with a gap");
            return id;
        }

        private void AnswerGlobal(uint name, string interfaceName, uint version) =>
            Answer(_registry, 0, [.. Bytes(name), .. Text(interfaceName), .. Bytes(version)]);

        private void AnswerState()
        {
            Answer(_state, 0, [.. Bytes(2), .. Bytes(0)]);
            Answer(_state, 0, [.. Bytes(0), .. Bytes(desktop.CapsLock ? 2u : 0)]);
            Answer(_state, 0, [.. Bytes(1), .. Bytes(2)]); // Num Lock is on
        }

        private void Answer(uint sender, uint opcode, byte[] arguments)
        {
            _answers.AddRange(Bytes(sender));
            _answers.AddRange(Bytes((uint)(8 + arguments.Length) << 16 | opcode));
            _answers.AddRange(arguments);
        }

        private void Flush()
        {
            var bytes = _answers.ToArray();
            _answers.Clear();
            int step = desktop.Delivery == Delivery.Split ? 1 : bytes.Length;
            for (int i = 0; i < bytes.Length; i += step) client.Send(bytes.AsSpan(i, step));
        }

        private bool ReadFully(byte[] buffer)
        {
            for (int length = 0; length < buffer.Length;)
            {
                int count = client.Receive(buffer.AsSpan(length));
                if (count == 0) return false;
                length += count;
            }
            return true;
        }

        private static uint Word(byte[] bytes, int index) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4 * index));

        private static byte[] Bytes(uint value) => BitConverter.GetBytes(value);

        private static byte[] Text(string value)
        {
            var text = Encoding.UTF8.GetBytes(value + "\0");
            return [.. Bytes((uint)text.Length), .. text, .. new byte[(4 - text.Length % 4) % 4]];
        }
    }
}
