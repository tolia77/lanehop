using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Desktop.Commands;
using Desktop.Models;
using Desktop.Services;
using Desktop.Services.Clipboard;
using Desktop.Services.Display;
using Desktop.Services.Interfaces;
using Desktop.WebSocket;

namespace Desktop.Host;

public enum HostConnection
{
    Disconnected,
    Connecting,
    Reconnecting,
    Connected,
}

/// <summary>Why the device is no longer signed in.</summary>
public enum SignedOutReason
{
    Requested,
    DeviceRemoved,
    SignInRejected,
}

/// <summary>
/// Makes this device controllable: owns the connection, runs the commands that arrive on it, syncs
/// the clipboard, and releases everything at exit. Uses no user-interface code, so it works the same
/// with a window, without one, and while windows come and go.
///
/// Process-wide singleton. It is the only listener of the connection; windows listen to the host.
/// </summary>
public sealed class DeviceHost
{
    /// <summary>Longest time <see cref="Shutdown"/> takes, so that a hung call cannot block the exit.</summary>
    internal static readonly TimeSpan ShutdownLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ShutdownStepLimit = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan OfferLimit = TimeSpan.FromMilliseconds(500);

    private readonly AuthService _auth;
    private readonly WebSocketClient _webSocket;
    private readonly CommandDispatcher _dispatcher;
    private readonly ITerminalService _terminal;
    private readonly InputStateTracker _inputTracker;
    private readonly IDisplayBackend _display;
    private readonly ISystemClipboard _clipboard;
    private readonly IAudioCaptureService? _audio;
    private readonly LogService _log;

    // Input commands (mouse.*/keyboard.*) MUST execute in the exact order received.
    // The receive path enqueues them synchronously (preserving order); a single
    // consumer drains FIFO. This prevents a fast mouse.up from overtaking a slow
    // mouse.down on the thread pool, which left the button stuck down (drag-on-tap).
    private readonly Channel<BaseRequest> _inputQueue = NewQueue<BaseRequest>();

    // Connection requests and permission changes run in the order received too: a change that
    // overtook the request before it would be replaced by the older permissions in that request. The
    // suspension of a guest's input waits here too, so that no older change can lift it.
    private readonly Channel<Func<Task>> _accessQueue = NewQueue<Func<Task>>();

    private readonly Task _inputLoop;
    private readonly Task _accessLoop;
    private readonly Lazy<Task> _shutdown;

    private readonly object _gate = new();
    private HostConnection _connection;
    private DateTime? _connectedSince;
    private bool _started;
    private bool _signingOut;
    private volatile bool _stopping;

    public DeviceHost(
        AuthService auth,
        WebSocketClient webSocket,
        CommandDispatcher dispatcher,
        ITerminalService terminal,
        InputStateTracker inputTracker,
        IDisplayBackend display,
        ISystemClipboard clipboard,
        LogService log,
        IAudioCaptureService? audio = null)
    {
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _webSocket = webSocket ?? throw new ArgumentNullException(nameof(webSocket));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _terminal = terminal ?? throw new ArgumentNullException(nameof(terminal));
        _inputTracker = inputTracker ?? throw new ArgumentNullException(nameof(inputTracker));
        _display = display ?? throw new ArgumentNullException(nameof(display));
        _clipboard = clipboard ?? throw new ArgumentNullException(nameof(clipboard));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _audio = audio;

        _inputLoop = Task.Run(() => ConsumeAsync(_inputQueue.Reader, HandleAsync));
        _accessLoop = Task.Run(() => ConsumeAsync(_accessQueue.Reader, step => step()));
        _shutdown = new Lazy<Task>(() => Task.Run(ReleaseEverythingAsync));

        _webSocket.ConnectionStatusChanged += OnConnectionStatusChanged;
        _webSocket.StatusMessage += OnStatusMessage;
        _webSocket.MessageReceived += OnMessageReceived;
        _webSocket.Subscribed += OnSubscribed;
        _webSocket.BackendSilent += SuspendGuestInput;
        _webSocket.SignInRejected += OnSignInRejected;
        _dispatcher.DirectInputReceived += OnDirectInput;
    }

    public HostConnection Connection
    {
        get { lock (_gate) return _connection; }
    }

    /// <summary>When the current connection was made, in UTC; null while not connected.</summary>
    public DateTime? ConnectedSince
    {
        get { lock (_gate) return _connectedSince; }
    }

    /// <summary>Raised after <see cref="Connection"/> changed, on any thread.</summary>
    public event Action? ConnectionChanged;

    /// <summary>False from the start of a sign-out. What still waits then must not run.</summary>
    private bool IsSignedIn
    {
        get { lock (_gate) return _started && !_signingOut; }
    }

    /// <summary>
    /// Raised once the device is signed out and disconnected, on any thread. <see cref="Start"/>
    /// connects it again after a new sign-in.
    /// </summary>
    public event Action<SignedOutReason>? SignedOut;

    /// <summary>
    /// Starts the clipboard, and connects if somebody is signed in. Returns whether somebody is.
    /// Does not wait for the connection. Call again after a sign-in; what already runs is left alone.
    /// </summary>
    public bool Start()
    {
        StartClipboard();

        if (!_auth.HasStoredTokens()) return false;
        lock (_gate)
        {
            if (_started || _stopping) return true;
            _started = true;
        }

        _log.Info("DeviceHost: connecting");
        SetConnection(HostConnection.Connecting);
        _ = Task.Run(async () =>
        {
            try { await _webSocket.StartAsync(); }
            catch (Exception ex) { _log.Error("DeviceHost: connecting failed", ex); }
        });
        return true;
    }

    private void StartClipboard()
    {
        // Does nothing while it runs, and retries a start that failed earlier.
        try { _clipboard.Start(); }
        catch (Exception ex) { _log.Error("DeviceHost: clipboard failed to start", ex); }
    }

    /// <summary>Disconnects, then signs this device out. Never throws.</summary>
    public Task SignOutAsync() => SignOutAsync(SignedOutReason.Requested);

    private async Task SignOutAsync(SignedOutReason reason)
    {
        lock (_gate)
        {
            if (_signingOut) return;
            _signingOut = true;
        }

        _log.Info($"DeviceHost: signing out ({reason})");
        try
        {
            // Before the slow part, which waits for the backend. Can take a moment itself, and the
            // caller may be a window.
            await Task.Run(EndViewerSession);
            await _webSocket.DisconnectAsync();
            await _auth.LogoutAsync();
        }
        catch (Exception ex)
        {
            _log.Error("DeviceHost: signing out failed", ex);
        }

        EndSession(reason);
    }

    private void OnSignInRejected()
    {
        lock (_gate)
        {
            // A sign-out ends the session itself, and may have done so already.
            if (_signingOut || !_started) return;
            _signingOut = true; // no command runs from here on
        }

        _log.Warning("DeviceHost: the sign-in is no longer accepted");
        EndViewerSession();
        EndSession(SignedOutReason.SignInRejected);
    }

    /// <summary>
    /// A viewer connected directly would go on without the backend: with the picture, files,
    /// clipboard and input.
    /// </summary>
    private void EndViewerSession()
    {
        Try("the viewer's session", _dispatcher.EndSession);
        Try("held input", ReleaseHeldInput);
    }

    private void EndSession(SignedOutReason reason)
    {
        lock (_gate)
        {
            _signingOut = false;
            _started = false;
        }

        SetConnection(HostConnection.Disconnected);
        SignedOut?.Invoke(reason);
    }

    // Connection

    private void SetConnection(HostConnection connection)
    {
        lock (_gate)
        {
            if (_connection == connection) return;
            _connection = connection;
            _connectedSince = connection == HostConnection.Connected ? DateTime.UtcNow : null;
        }

        ConnectionChanged?.Invoke();
    }

    private void OnConnectionStatusChanged(bool connected)
    {
        // The exit releases everything itself, in its own order.
        if (_stopping) return;

        if (connected)
        {
            // Whatever was announced while there was no connection never arrived.
            SuspendGuestInput();
            SetConnection(HostConnection.Connected);
            return;
        }

        // A failed attempt does not end the reconnecting.
        if (Connection != HostConnection.Reconnecting) SetConnection(HostConnection.Disconnected);
        // The viewers can no longer stop or release anything through the backend. One who is connected
        // directly still releases their own input.
        Try("terminals after a disconnect", _terminal.DisposeAllSessions);
        Try("held input after a disconnect", ReleaseRelayedInput);
    }

    private void OnStatusMessage(string message)
    {
        _log.Info($"DeviceHost: {message}");
        if (message.StartsWith("Reconnecting", StringComparison.Ordinal)) SetConnection(HostConnection.Reconnecting);
    }

    private void OnSubscribed()
    {
        _ = _dispatcher.ResendFailedStatusAsync();
        // Behind the suspension that came with the connection.
        _accessQueue.Writer.TryWrite(() => RunAsync("asking for permissions", _dispatcher.RequestSuspendedPermissionsAsync));
    }

    private void SuspendGuestInput() => _accessQueue.Writer.TryWrite(
        () => RunAsync("suspending a guest's input", () => _dispatcher.SuspendGuestInputAsync(_auth.GetUserId())));

    private async Task RunAsync(string what, Func<Task> step)
    {
        if (_stopping) return;
        try { await step(); }
        catch (Exception ex) { _log.Error($"DeviceHost: {what} failed", ex); }
    }

    private void ReleaseHeldInput()
    {
        // Refused input never pressed anything, so there is nothing to release.
        if (_display.InputStatus.IsAvailable) _inputTracker.ReleaseAll(_display.Keyboard, _display.Mouse);
    }

    private void ReleaseRelayedInput()
    {
        if (_display.InputStatus.IsAvailable)
            _inputTracker.Release(InputSource.Relayed, _display.Keyboard, _display.Mouse);
    }

    private void Try(string what, Action release)
    {
        try { release(); }
        catch (Exception ex) { _log.Warning($"DeviceHost: releasing {what} failed: {ex.GetType().Name}: {ex.Message}"); }
    }

    // Commands

    private void OnMessageReceived(string text)
    {
        if (_stopping) return;

        // Parse + route synchronously on the receive thread so input commands keep
        // their received order. The payload JsonElement is cloned because dispatch
        // now happens after the JsonDocument 'using' scope (queued or on a Task).
        BaseRequest request;
        try
        {
            // ActionCable wraps channel data in a "message" property
            using var doc = JsonDocument.Parse(text);

            if (!doc.RootElement.TryGetProperty("message", out var message) ||
                message.ValueKind != JsonValueKind.Object)
            {
                _log.Info($"DeviceHost: ignored a message that is not a command ({text.Length} characters)");
                return;
            }

            request = ReadRequest(message);
        }
        catch (Exception ex)
        {
            _log.Error("DeviceHost: unreadable message", ex);
            return;
        }

        var command = request.Command;
        if (string.IsNullOrEmpty(command))
        {
            _log.Warning("DeviceHost: message has no command field");
        }
        else if (command == "device.deleted")
        {
            _log.Warning("DeviceHost: this device was removed from the account");
            // Not here: disconnecting ends the loop that is calling.
            _ = Task.Run(() => SignOutAsync(SignedOutReason.DeviceRemoved));
        }
        // Everything outside the two queues runs concurrently: terminal and file operations can take
        // long and must not block input.
        else if (command.StartsWith("mouse.", StringComparison.Ordinal) ||
                 command.StartsWith("keyboard.", StringComparison.Ordinal))
        {
            _inputQueue.Writer.TryWrite(request);
        }
        else if (command is "webrtc.offer" or "permissions.update")
        {
            _accessQueue.Writer.TryWrite(() => HandleAsync(request));
        }
        else
        {
            _ = Task.Run(() => HandleAsync(request));
        }
    }

    /// <summary>
    /// Joins the relayed input, so all of it runs one at a time. The dispatcher refuses what may not
    /// run, in its turn: a permission can still be withdrawn while it waits.
    /// </summary>
    private void OnDirectInput(BaseRequest request) => _inputQueue.Writer.TryWrite(request);

    /// <summary>
    /// Drains a queue one at a time, in order. For input, serializing
    /// mouse/keyboard dispatch guarantees down→move→up execute in the sequence
    /// they were received (a faster handler can no longer overtake a slower one).
    /// </summary>
    private static async Task ConsumeAsync<T>(ChannelReader<T> queue, Func<T, Task> run)
    {
        await foreach (var item in queue.ReadAllAsync()) await run(item);
    }

    private async Task HandleAsync(BaseRequest request)
    {
        if (_stopping || !IsSignedIn) return;
        try { await _dispatcher.HandleRequestAsync(request); }
        catch (Exception ex) { _log.Error($"DeviceHost: command {request.Command} failed", ex); }
    }

    private static Channel<T> NewQueue<T>() => Channel.CreateUnbounded<T>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    /// <summary>
    /// Copies a command envelope out of its JsonDocument, so it stays valid after the document
    /// is disposed.
    /// </summary>
    internal static BaseRequest ReadRequest(JsonElement message) => new()
    {
        Id = GetIdProperty(message),
        Command = GetStringProperty(message, "command", ""),
        Payload = message.TryGetProperty("payload", out var payload) ? payload.Clone() : default,
        Permissions = message.TryGetProperty("permissions", out var permissions) ? permissions.Clone() : default
    };

    private static string GetStringProperty(JsonElement element, string propertyName, string defaultValue)
    {
        return element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? defaultValue
            : defaultValue;
    }

    private static string? GetIdProperty(JsonElement element)
    {
        if (!element.TryGetProperty("id", out var idProp))
            return null;

        return idProp.ValueKind switch
        {
            JsonValueKind.String => idProp.GetString(),
            JsonValueKind.Number => idProp.GetRawText(),
            _ => null
        };
    }

    // Exit

    /// <summary>
    /// Stops taking commands and releases everything, at the end of the process. Returns when that is
    /// done or after <see cref="ShutdownLimit"/>. May be called from several threads; it happens once.
    /// </summary>
    public void Shutdown()
    {
        if (!_shutdown.Value.Wait(ShutdownLimit))
            _log.Warning($"DeviceHost: not everything was released within {ShutdownLimit.TotalSeconds} s, exiting anyway");
    }

    private async Task ReleaseEverythingAsync()
    {
        _log.Info("DeviceHost: shutting down");
        _stopping = true;
        _inputQueue.Writer.TryComplete();
        _accessQueue.Writer.TryComplete();

        // Held input goes first: a key that stays down harms the user most. The command that is
        // running could still press one, so it finishes before that.
        var inputEnded = await ReleaseAsync("the last input command", () => _inputLoop);
        await ReleaseAsync("held input", ReleaseHeldInput);

        // An offer in progress could start what is being stopped here.
        var streamsEnded = await ReleaseAsync("video and sound", async () =>
        {
            await Task.WhenAny(_accessLoop, Task.Delay(OfferLimit));
            _dispatcher.Dispose();
        });
        await ReleaseAsync("sound capture", () => _audio?.Dispose());
        await ReleaseAsync("terminals", _terminal.DisposeAllSessions);
        await ReleaseAsync("clipboard", _clipboard.Dispose);
        // A capture or an input command that still runs would crash without the display. The system
        // closes it at exit.
        if (streamsEnded && inputEnded) await ReleaseAsync("screen and input", _display.Dispose);
        await ReleaseAsync("connection", _webSocket.DisconnectAsync);
        await ReleaseAsync("connection resources", _webSocket.Dispose);
        _log.Info("DeviceHost: shut down");
    }

    private Task<bool> ReleaseAsync(string what, Action release) =>
        ReleaseAsync(what, () =>
        {
            release();
            return Task.CompletedTask;
        });

    /// <summary>False when it did not end in time. A failure is logged and counts as ended.</summary>
    private async Task<bool> ReleaseAsync(string what, Func<Task> release)
    {
        try
        {
            await Task.Run(release).WaitAsync(ShutdownStepLimit);
            return true;
        }
        catch (TimeoutException)
        {
            _log.Warning($"DeviceHost: {what} not released within {ShutdownStepLimit.TotalSeconds} s");
            return false;
        }
        catch (Exception ex)
        {
            _log.Error($"DeviceHost: releasing {what} failed", ex);
            return true;
        }
    }
}
