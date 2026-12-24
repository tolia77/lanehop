using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Socket = System.Net.WebSockets.WebSocket;

namespace Desktop.Tests.Host;

/// <summary>A local stand-in for the backend: the cable the device connects to, and its web API.</summary>
internal sealed class CableServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly ConcurrentDictionary<Socket, bool> _live = new();
    private readonly BlockingCollection<JsonElement> _received = new();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly Timer _ping;
    private int _connections;

    public CableServer(int? port = null)
    {
        Port = port ?? FreePort();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();
        _ = AcceptAsync();
        _ping = new Timer(_ => _ = PingAsync(), null, PingInterval, PingInterval);
    }

    /// <summary>More often than the real backend, so that tests can use a short silence limit.</summary>
    private static readonly TimeSpan PingInterval = TimeSpan.FromMilliseconds(100);

    public int Port { get; }
    public string CableUrl => $"ws://127.0.0.1:{Port}/cable";

    /// <summary>How many connections were ever made, and how many are open.</summary>
    public int Connections => _connections;
    public int Live => _live.Count;

    /// <summary>Whether a subscription is confirmed. Until then the real backend drops messages.</summary>
    public bool Confirms { get; set; } = true;
    /// <summary>Whether the backend hangs: connections open and stay open, but nothing comes until it ends.</summary>
    public bool Frozen { get; set; }
    /// <summary>Whether new connections are refused.</summary>
    public bool Down { get; set; }
    /// <summary>Whether connections are turned away as signed out.</summary>
    public bool RejectsSignIn { get; set; }
    /// <summary>The answer to every web API request.</summary>
    public HttpStatusCode ApiStatus { get; set; } = HttpStatusCode.OK;

    public static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch { return; }

            if (context.Request.IsWebSocketRequest && !Down)
            {
                _ = ServeAsync(context);
                continue;
            }

            context.Response.StatusCode = Down ? 503 : (int)ApiStatus;
            context.Response.Close();
        }
    }

    private async Task ServeAsync(HttpListenerContext context)
    {
        var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
        Interlocked.Increment(ref _connections);
        _live[socket] = true;
        try
        {
            if (RejectsSignIn)
            {
                await SendAsync(socket, """{"type":"disconnect","reason":"unauthorized","reconnect":false}""");
            }

            var buffer = new byte[1 << 20];
            while (socket.State == WebSocketState.Open)
            {
                var length = 0;
                WebSocketReceiveResult part;
                do
                {
                    part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length), default);
                    length += part.Count;
                }
                while (!part.EndOfMessage);
                if (part.MessageType == WebSocketMessageType.Close) break;

                using var message = JsonDocument.Parse(buffer.AsMemory(0, length));
                if (message.RootElement.GetProperty("command").GetString() == "subscribe")
                {
                    while (Frozen) await Task.Delay(20);
                    if (Confirms) await SendAsync(socket, """{"type":"confirm_subscription"}""");
                }
                else
                {
                    using var data = JsonDocument.Parse(message.RootElement.GetProperty("data").GetString()!);
                    _received.Add(data.RootElement.Clone());
                }
            }

            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, default);
        }
        catch
        {
            // The device or the test closed the connection.
        }
        finally
        {
            _live.TryRemove(socket, out _);
            socket.Dispose();
        }
    }

    private async Task SendAsync(Socket socket, string text)
    {
        await _sending.WaitAsync();
        try { await socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, default); }
        finally { _sending.Release(); }
    }

    private async Task PingAsync()
    {
        foreach (var socket in _live.Keys)
        {
            if (Frozen) return;
            try { await SendAsync(socket, """{"type":"ping","message":1}"""); }
            catch { /* The device or the test closed the connection. */ }
        }
    }

    /// <summary>Sends the device a command, as the backend passes it on from a browser.</summary>
    public async Task CommandAsync(string command, object? payload = null, string? id = null, object? permissions = null)
    {
        var text = JsonSerializer.Serialize(new { message = new { id, command, payload = payload ?? new { }, permissions } });
        foreach (var socket in _live.Keys) await SendAsync(socket, text);
    }

    /// <summary>The next message from the device that matches; earlier ones are dropped.</summary>
    public Task<JsonElement> ReceiveAsync(Func<JsonElement, bool> matches, TimeSpan? limit = null) => Task.Run(() =>
    {
        using var timeout = new CancellationTokenSource(limit ?? TimeSpan.FromSeconds(10));
        while (true)
        {
            var message = _received.Take(timeout.Token);
            if (matches(message)) return message;
        }
    });

    /// <summary>Ends every connection, like a backend that restarts.</summary>
    public async Task DropAsync()
    {
        foreach (var socket in _live.Keys)
            await socket.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, null, default);
    }

    public void Dispose()
    {
        _ping.Dispose();
        foreach (var socket in _live.Keys) socket.Abort();
        _listener.Close();
    }
}
