using System;
using System.Diagnostics;
using System.IO;
using Desktop.Services.Display;
using HelperProtocol;

namespace Desktop.Platform.Linux.Helper;

/// <summary>
/// Keeps one connection to the helper and opens it again when it is lost. Never waits longer than
/// <see cref="ReplyTimeoutMs"/> for an answer. For one thread at a time.
/// </summary>
internal sealed class HelperClient(string socketPath) : IDisposable
{
    /// <summary>An answer normally takes a few milliseconds.</summary>
    public const int ReplyTimeoutMs = 500;

    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromMilliseconds(ReplyTimeoutMs);

    private readonly RetryThrottle _connecting = new();
    private readonly byte[] _buffer = new byte[Messages.MaxSize];
    private HelperSocket? _socket;
    private ReplyStatus? _refusal;

    /// <summary>
    /// Null when the helper does not answer. The caller disposes the picture, which only
    /// <see cref="ReplyStatus.Ok"/> carries.
    /// </summary>
    public (ReplyStatus Status, Picture? Picture)? Ask(RequestKind kind) => Ask(Messages.Request(kind), ReplyTimeout);

    /// <inheritdoc cref="Ask(RequestKind)"/>
    /// <param name="timeout">For the whole exchange.</param>
    public (ReplyStatus Status, Picture? Picture)? Ask(byte[] request, TimeSpan timeout)
    {
        long started = Stopwatch.GetTimestamp();
        if (_socket == null)
        {
            // A refusal stands until the next attempt; without one the helper is not there.
            if (!_connecting.TryBegin()) return _refusal is { } refusal ? (refusal, null) : null;
            _refusal = null;
        }
        try
        {
            _socket ??= HelperSocket.Connect(socketPath);
            _socket.Send(request, [], timeout);
            var left = timeout - Stopwatch.GetElapsedTime(started);
            var received = _socket.Receive(_buffer, left > TimeSpan.Zero ? left : TimeSpan.Zero);
            var answer = Read(received);
            // The helper hangs up after these two.
            if (answer is { Status: ReplyStatus.OtherProgram or ReplyStatus.OtherVersion }) _refusal = answer.Value.Status;
            if (answer is null || _refusal != null) Disconnect();
            return answer;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidDataException)
        {
            // A late answer must not be taken for the answer to the next request.
            Disconnect();
            return null;
        }
    }

    private (ReplyStatus Status, Picture? Picture)? Read(Received received)
    {
        if (received.IsClosed) return null;
        Picture? picture = null;
        try
        {
            (var status, picture) = Messages.ReadReply(_buffer.AsSpan(0, received.Length), received.Descriptors);
            return (status, picture);
        }
        finally
        {
            if (picture == null)
                foreach (int descriptor in received.Descriptors) HelperSocket.CloseDescriptor(descriptor);
        }
    }

    /// <summary>The helper releases everything that this connection holds.</summary>
    public void Disconnect()
    {
        _socket?.Dispose();
        _socket = null;
    }

    public void Dispose() => Disconnect();
}
