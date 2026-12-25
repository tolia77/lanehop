using HelperProtocol;

namespace ScreenHelper;

/// <summary>Takes the buffers of the current picture. For one thread.</summary>
internal interface IPictureSource : IDisposable
{
    /// <summary>
    /// <see cref="ReplyStatus.NoPicture"/>, <see cref="ReplyStatus.Unreadable"/>, or
    /// <see cref="ReplyStatus.Ok"/> with a picture that the caller disposes.
    /// </summary>
    (ReplyStatus Status, Picture? Picture) Read();
}

/// <summary>
/// Answers requests on the local socket, each connection on its own thread. Every request is checked
/// again. The graphics card is open only while a permitted caller is connected.
/// </summary>
internal sealed class HelperServer : IDisposable
{
    /// <summary>The app asks at least once a second, so a longer silence means it is stuck.</summary>
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan LogSpacing = TimeSpan.FromMinutes(1);

    private const int MaxPerUser = 4;
    private const int MaxRefused = 8;

    private readonly HelperSocket _listener;
    private readonly Func<Caller, ReplyStatus> _check;
    private readonly Func<IPictureSource> _openSource;
    private readonly Action<string> _log;
    private readonly object _sync = new();
    private readonly Dictionary<uint, int> _perUser = [];
    private int _refused;
    private readonly Dictionary<string, DateTime> _loggedAt = [];
    private volatile bool _stopping;

    public HelperServer(
        string socketPath, Func<Caller, ReplyStatus> check, Func<IPictureSource> openSource, Action<string> log)
    {
        _check = check;
        _openSource = openSource;
        _log = log;
        _listener = HelperSocket.Listen(socketPath);
    }

    /// <summary>Returns after <see cref="Stop"/>.</summary>
    public void Run()
    {
        Log("ready");
        while (!_stopping)
        {
            try
            {
                if (_listener.Accept() is { } connection) Start(connection);
                else if (!_stopping) Thread.Sleep(100); // out of descriptors, for example
            }
            catch (IOException ex)
            {
                Log($"accepting failed: {ex.Message}");
                Thread.Sleep(100);
            }
        }
    }

    public void Stop()
    {
        _stopping = true;
        _listener.Shutdown();
    }

    public void Dispose() => _listener.Dispose();

    /// <summary>
    /// Other programs get their own few places, so that they cannot keep the app out by filling all.
    /// </summary>
    private void Start(HelperSocket connection)
    {
        uint user = 0;
        bool refused = true, counted = false;
        try
        {
            var peer = connection.Peer();
            user = peer.Uid;
            refused = _check(peer) == ReplyStatus.OtherProgram;
            lock (_sync)
            {
                int others = refused ? _refused : _perUser.GetValueOrDefault(user);
                if (others < (refused ? MaxRefused : MaxPerUser))
                {
                    Count(user, refused, 1);
                    counted = true;
                }
            }
            if (!counted)
            {
                connection.Dispose();
                return;
            }
            new Thread(() => Serve(connection, user, refused)) { IsBackground = true }.Start();
        }
        catch (Exception ex)
        {
            Log($"a connection could not be served: {ex.Message}");
            connection.Dispose();
            if (counted) lock (_sync) Count(user, refused, -1);
        }
    }

    private void Count(uint user, bool refused, int change)
    {
        if (refused)
        {
            _refused += change;
            return;
        }
        int count = _perUser.GetValueOrDefault(user) + change;
        if (count > 0) _perUser[user] = count;
        else _perUser.Remove(user);
    }

    private void Serve(HelperSocket connection, uint user, bool refused)
    {
        IPictureSource? source = null;
        try
        {
            while (Answer(connection, refused, ref source)) { }
        }
        catch (TimeoutException)
        {
            // The app connects again when it needs to.
        }
        catch (IOException)
        {
            // The app went away.
        }
        catch (Exception ex)
        {
            Log($"a connection failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            source?.Dispose();
            connection.Dispose();
            lock (_sync) Count(user, refused, -1);
        }
    }

    /// <summary>Returns false when the connection is over.</summary>
    /// <param name="refused">Another program opened the connection, so nobody is served on it.</param>
    private bool Answer(HelperSocket connection, bool refused, ref IPictureSource? source)
    {
        Span<byte> buffer = stackalloc byte[64];
        var received = connection.Receive(buffer, refused ? SendTimeout : IdleTimeout);
        foreach (int descriptor in received.Descriptors) HelperSocket.CloseDescriptor(descriptor);
        if (received.IsClosed) return false;

        if (Messages.ReadRequest(buffer[..received.Length]) is not { } request)
        {
            Log("refused an app of another version");
            Reply(connection, ReplyStatus.OtherVersion);
            return false;
        }

        // Also the sender of this message, who need not be the one that opened the connection.
        if (received.Sender is not { } sender) return false;
        var access = refused ? ReplyStatus.OtherProgram : _check(sender);
        if (access != ReplyStatus.Ok)
        {
            Log($"refused user {sender.Uid}: {access}");
            source?.Dispose();
            source = null;
            Reply(connection, access);
            return access != ReplyStatus.OtherProgram;
        }
        if (request == RequestKind.Check)
        {
            Reply(connection, ReplyStatus.Ok);
            return true;
        }

        if (source == null)
        {
            source = _openSource();
            Log($"serving user {sender.Uid}");
        }
        var (status, picture) = source.Read();
        using (picture)
        {
            // The user may have been switched while the buffers were taken.
            if (picture != null) status = _check(sender);
            if (picture == null || status != ReplyStatus.Ok)
            {
                Reply(connection, status);
                return true;
            }
            var (message, descriptors) = Messages.Reply(picture);
            connection.Send(message, descriptors, SendTimeout);
            return true;
        }
    }

    private static void Reply(HelperSocket connection, ReplyStatus status) =>
        connection.Send(Messages.Reply(status), [], SendTimeout);

    /// <summary>Callers keep asking, so the same line is written once a minute at most.</summary>
    private void Log(string line)
    {
        var now = DateTime.UtcNow;
        lock (_sync)
        {
            if (_loggedAt.TryGetValue(line, out var last) && now >= last && now - last < LogSpacing) return;
            _loggedAt[line] = now;
        }
        _log(line);
    }
}
