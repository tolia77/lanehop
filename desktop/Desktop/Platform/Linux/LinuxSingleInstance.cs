using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Services;
using Desktop.Services.Interfaces;

namespace Desktop.Platform.Linux;

/// <summary>
/// A locked file marks the running copy, and a socket next to it carries requests for the window.
/// The system drops the lock when the process ends, so a crash leaves nothing that blocks a start.
/// </summary>
internal sealed class LinuxSingleInstance(LogService log, string directory) : ISingleInstance
{
    private const int PendingRequests = 8;
    private static readonly TimeSpan ActivateTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ActivateRetryInterval = TimeSpan.FromMilliseconds(50);

    private readonly string _lockPath = Path.Combine(directory, "instance.lock");
    private readonly string _socketPath = Path.Combine(directory, "instance.sock");
    private FileStream? _lock;
    private Socket? _listener;

    /// <summary>
    /// The runtime directory belongs to one user and is the same for each of their launches,
    /// whether from the menu, a terminal or autostart.
    /// </summary>
    public static string DirectoryFor(Func<string, string?> getEnvironmentVariable, string home)
    {
        var runtimeDir = getEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrEmpty(runtimeDir)) return Path.Combine(runtimeDir, "lanehop");

        var dataHome = getEnvironmentVariable("XDG_DATA_HOME");
        return Path.Combine(
            string.IsNullOrEmpty(dataHome) ? Path.Combine(home, ".local", "share") : dataHome, "lanehop");
    }

    public bool TryClaim()
    {
        try
        {
            Directory.CreateDirectory(directory);
            _lock = new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when (IsHeldByAnother(ex))
        {
            return false;
        }
        catch (Exception ex)
        {
            log.Warning($"Single instance: could not check for a running copy: {ex.GetType().Name}: {ex.Message}");
            return true;
        }

        try
        {
            // Left by a crash: the lock proves nobody listens on it.
            File.Delete(_socketPath);
            _listener = NewSocket();
            _listener.Bind(new UnixDomainSocketEndPoint(_socketPath));
            _listener.Listen(PendingRequests);
        }
        catch (Exception ex)
        {
            log.Warning($"Single instance: another launch cannot open this window: {ex.GetType().Name}: {ex.Message}");
            _listener?.Dispose();
            _listener = null;
        }

        return true;
    }

    public void ActivateRunningCopy()
    {
        using var timeout = new CancellationTokenSource(ActivateTimeout);
        while (true)
        {
            try
            {
                // Connecting is the whole message.
                using var socket = NewSocket();
                socket.ConnectAsync(new UnixDomainSocketEndPoint(_socketPath), timeout.Token)
                    .AsTask().GetAwaiter().GetResult();
                return;
            }
            catch (SocketException) when (!timeout.IsCancellationRequested)
            {
                // The running copy may hold the lock and not listen yet.
                Thread.Sleep(ActivateRetryInterval);
            }
            catch (Exception ex)
            {
                log.Warning($"Single instance: the running copy did not answer: {ex.GetType().Name}: {ex.Message}");
                return;
            }
        }
    }

    public void OnActivationRequested(Action callback)
    {
        if (_listener is { } listener) _ = ListenAsync(listener, callback);
    }

    private async Task ListenAsync(Socket listener, Action callback)
    {
        while (true)
        {
            try
            {
                using var request = await listener.AcceptAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Null after Dispose, which ends the wait on purpose.
                if (_listener is not null) log.Error("Single instance: stopped listening", ex);
                return;
            }

            try { callback(); }
            catch (Exception ex) { log.Error("Single instance: could not show the window", ex); }
        }
    }

    public void Dispose()
    {
        if (_listener is { } listener)
        {
            _listener = null;
            listener.Dispose();
            // Before the lock goes: after that the path may belong to the next copy.
            try { File.Delete(_socketPath); }
            catch (Exception ex) { log.Warning($"Single instance: socket not removed: {ex.Message}"); }
        }

        _lock?.Dispose();
        _lock = null;
    }

    private static Socket NewSocket() => new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

    // .NET passes on the errno of a refused lock, EWOULDBLOCK: 11 on Linux, 35 on macOS (tests).
    private static bool IsHeldByAnother(IOException ex) => ex.HResult is 11 or 35;
}
