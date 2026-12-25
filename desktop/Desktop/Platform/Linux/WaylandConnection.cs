using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Desktop.Platform.Linux;

/// <summary>
/// The few Wayland messages that are needed to call a desktop's own interfaces. A message is the
/// object's id, a word with size and opcode, and the arguments. For one thread at a time.
/// Failures are an <see cref="IOException"/> when the desktop refuses or hangs up and a
/// <see cref="TimeoutException"/> when it is silent; neither carries anything that was sent.
/// </summary>
internal sealed class WaylandConnection : IDisposable
{
    public delegate void EventHandler(uint sender, int opcode, ReadOnlySpan<byte> arguments);

    private const int HeaderSize = 8;
    private const uint DisplayId = 1;
    private const int DisplaySync = 0, DisplayGetRegistry = 1, DisplayError = 0;
    private const int RegistryBind = 0, RegistryGlobal = 0;

    private readonly TimeSpan _answerTimeout;
    private readonly Socket _socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    private readonly Dictionary<string, (uint Name, uint Version)> _globals = [];
    private readonly MemoryStream _unsent = new();
    private readonly uint _registry;
    private byte[] _received = new byte[4096];
    private int _receivedLength;
    private uint _lastId = DisplayId;

    /// <summary>Connects and learns which interfaces the desktop has.</summary>
    /// <param name="answerTimeout">For each single answer.</param>
    public WaylandConnection(string socketPath, TimeSpan answerTimeout)
    {
        _answerTimeout = answerTimeout;
        try
        {
            Connect(socketPath);
            _registry = NewId();
            Request(DisplayId, DisplayGetRegistry, Word(_registry));
            RoundTrip();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Receives the events of bound objects, during <see cref="RoundTrip"/>.</summary>
    public event EventHandler? EventReceived;

    /// <summary>The path from the session's environment, or null when it has none.</summary>
    public static string? FindSocket(Func<string, string?> getEnvironmentVariable)
    {
        var display = getEnvironmentVariable("WAYLAND_DISPLAY");
        if (string.IsNullOrWhiteSpace(display)) display = "wayland-0";
        if (Path.IsPathRooted(display)) return display;
        var directory = getEnvironmentVariable("XDG_RUNTIME_DIR");
        return string.IsNullOrWhiteSpace(directory) ? null : Path.Combine(directory, display);
    }

    /// <summary>The new object's id, or null when the desktop lacks the interface in this version.</summary>
    public uint? Bind(string interfaceName, uint version)
    {
        if (!_globals.TryGetValue(interfaceName, out var global) || global.Version < version) return null;
        uint id = NewId();
        Request(_registry, RegistryBind, Word(global.Name), Text(interfaceName), Word(version), Word(id));
        return id;
    }

    /// <summary>Queues a request; <see cref="RoundTrip"/> sends it.</summary>
    public void Request(uint target, int opcode, params ReadOnlySpan<byte[]> arguments)
    {
        int size = HeaderSize;
        foreach (var argument in arguments) size += argument.Length;
        _unsent.Write(Word(target));
        _unsent.Write(Word((uint)size << 16 | (uint)opcode));
        foreach (var argument in arguments) _unsent.Write(argument);
    }

    /// <summary>Sends what is queued and returns once the desktop has handled it.</summary>
    public void RoundTrip()
    {
        long started = Stopwatch.GetTimestamp();
        uint callback = NewId();
        Request(DisplayId, DisplaySync, Word(callback));
        try
        {
            _socket.SendTimeout = LeftMs(started);
            _socket.Send(_unsent.GetBuffer().AsSpan(0, (int)_unsent.Length));
            _unsent.SetLength(0);
            while (!HandleReceived(callback)) Receive(LeftMs(started));
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.TimedOut or SocketError.WouldBlock)
        {
            throw Silent();
        }
        catch (SocketException ex)
        {
            throw new IOException("The desktop closed the connection.", ex);
        }
    }

    public static byte[] Word(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        return bytes;
    }

    /// <summary>Length with the final zero, the text, and zeros up to a whole word.</summary>
    public static byte[] Text(string value)
    {
        int length = Encoding.UTF8.GetByteCount(value) + 1;
        var bytes = new byte[4 + (length + 3) / 4 * 4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)length);
        Encoding.UTF8.GetBytes(value, bytes.AsSpan(4));
        return bytes;
    }

    public static uint ReadWord(ReadOnlySpan<byte> arguments, int index) =>
        arguments.Length >= 4 * (index + 1)
            ? BinaryPrimitives.ReadUInt32LittleEndian(arguments[(4 * index)..])
            : throw Unreadable();

    private void Connect(string socketPath)
    {
        using var timeout = new CancellationTokenSource(_answerTimeout);
        try
        {
            _socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), timeout.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            throw Silent();
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException) // the latter for a path that is too long
        {
            throw new IOException("The desktop cannot be reached.", ex);
        }
    }

    /// <summary>Ids have to be used without gaps.</summary>
    private uint NewId() => ++_lastId;

    private int LeftMs(long started)
    {
        var left = _answerTimeout - Stopwatch.GetElapsedTime(started);
        return left > TimeSpan.Zero ? (int)Math.Ceiling(left.TotalMilliseconds) : throw Silent();
    }

    private void Receive(int timeoutMs)
    {
        if (_receivedLength == _received.Length) Array.Resize(ref _received, 2 * _received.Length);
        _socket.ReceiveTimeout = timeoutMs;
        int count = _socket.Receive(_received.AsSpan(_receivedLength));
        if (count == 0) throw new IOException("The desktop closed the connection.");
        _receivedLength += count;
    }

    /// <summary>Handles all whole messages. Returns whether the callback was among them.</summary>
    private bool HandleReceived(uint callback)
    {
        bool done = false;
        int start = 0;
        while (_receivedLength - start >= HeaderSize)
        {
            var rest = _received.AsSpan(start, _receivedLength - start);
            uint sender = ReadWord(rest, 0), sizeAndOpcode = ReadWord(rest, 1);
            int size = (int)(sizeAndOpcode >> 16), opcode = (int)(sizeAndOpcode & 0xFFFF);
            if (size < HeaderSize) throw Unreadable();
            if (size > rest.Length) break;
            var arguments = rest[HeaderSize..size];
            start += size;

            if (sender == callback) done = true;
            else if (sender == _registry && opcode == RegistryGlobal) AddGlobal(arguments);
            // Its text is left out: it may describe the request.
            else if (sender == DisplayId && opcode == DisplayError) throw new IOException("The desktop refused a request.");
            else if (sender != DisplayId) EventReceived?.Invoke(sender, opcode, arguments);
        }
        _received.AsSpan(start, _receivedLength - start).CopyTo(_received);
        _receivedLength -= start;
        return done;
    }

    private void AddGlobal(ReadOnlySpan<byte> arguments)
    {
        uint length = ReadWord(arguments, 1);
        if (length == 0 || length > arguments.Length - 12) throw Unreadable();
        var name = Encoding.UTF8.GetString(arguments.Slice(8, (int)length - 1));
        _globals[name] = (ReadWord(arguments, 0), ReadWord(arguments, arguments.Length / 4 - 1));
    }

    private static TimeoutException Silent() => new("The desktop does not answer.");

    private static IOException Unreadable() => new("The desktop sent an unreadable message.");

    public void Dispose() => _socket.Dispose();
}
