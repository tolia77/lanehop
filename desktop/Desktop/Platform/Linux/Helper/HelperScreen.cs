using System;
using System.Threading;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Interfaces;
using Desktop.Services.Video;
using HelperProtocol;

namespace Desktop.Platform.Linux.Helper;

/// <summary>Turns the buffers that belong to one picture into an ordinary frame.</summary>
internal interface ILayerDrawer : IDisposable
{
    /// <summary>Throws when the graphics card or its libraries do not allow it. Can be called on any thread.</summary>
    ScreenFrame Draw(Picture picture, ScreenFrame? recycled);
}

/// <summary>What the last picture said about its monitor.</summary>
/// <param name="Monitor">Name of its connector, empty when that is not known.</param>
/// <param name="MonitorCount">How many monitors the desktop uses.</param>
internal sealed record ShownPicture(int Width, int Height, string Monitor, int MonitorCount);

/// <summary>
/// Takes pictures with the help of the root service. Always answers with a new picture, because the
/// same buffer can hold another one.
/// </summary>
internal sealed class HelperScreen : IScreenCaptureService
{
    /// <summary>Preparing the graphics card is costly, so it is not tried for every picture.</summary>
    private const int DrawerSpacingMs = 1000;

    private readonly HelperClient _client;
    private readonly Func<uint, ILayerDrawer> _openDrawer;
    private readonly LogService _log;
    private readonly object _sync = new();
    private readonly RetryThrottle _openingDrawer = new(DrawerSpacingMs);
    private ILayerDrawer? _drawer;
    private uint _drawerNode;
    private string? _lastProblem;
    private long _lastCaptureMs;
    private volatile ShownPicture? _shown;
    private bool _disposed;

    /// <param name="openDrawer">Prepares the graphics card with the given render node.</param>
    public HelperScreen(HelperClient client, Func<uint, ILayerDrawer> openDrawer, LogService log)
    {
        _client = client;
        _openDrawer = openDrawer;
        _log = log;
    }

    /// <summary><see cref="Environment.TickCount64"/> at the end of the last capture; 0 before the first.</summary>
    public long LastCaptureMs => Interlocked.Read(ref _lastCaptureMs);

    /// <summary>The last picture, also while there is none now. Null before the first.</summary>
    public ShownPicture? Shown => _shown;

    /// <summary>Whether the helper is there and would answer. Takes no picture.</summary>
    public bool IsServed()
    {
        lock (_sync) return !_disposed && _client.Ask(RequestKind.Check) is { Status: ReplyStatus.Ok };
    }

    public ScreenCaptureResult Capture(ScreenFrame? recycled = null)
    {
        lock (_sync)
        {
            try
            {
                return _disposed ? ScreenCaptureResult.Lost : TakePicture(recycled);
            }
            finally
            {
                Interlocked.Exchange(ref _lastCaptureMs, Environment.TickCount64);
            }
        }
    }

    private ScreenCaptureResult TakePicture(ScreenFrame? recycled)
    {
        if (_client.Ask(RequestKind.Picture) is not var (status, picture))
            return ScreenCaptureResult.LostBecause(UnavailableReason.HelperMissing);

        using (picture)
        {
            switch (status)
            {
                case ReplyStatus.Ok when picture != null:
                    var shown = new ShownPicture(picture.Width, picture.Height, picture.Monitor, picture.MonitorCount);
                    if (_shown != shown) _shown = shown;
                    return Draw(picture, recycled);
                // Another user is in front of the screen, so there is nothing of this one to see.
                case ReplyStatus.NoPicture or ReplyStatus.OtherUser:
                    return ScreenCaptureResult.Lost;
                case ReplyStatus.Unreadable:
                    return Problem(UnavailableReason.GpuUnsupported, "it cannot read this graphics card");
                case ReplyStatus.OtherProgram:
                    return Problem(UnavailableReason.Error,
                        $"it answers only {HelperPaths.App}; after an update, start the app again");
                case ReplyStatus.OtherVersion:
                    return Problem(UnavailableReason.Error, "it has another version than the app");
                default:
                    return Problem(UnavailableReason.Error, $"unexpected answer {status}");
            }
        }
    }

    private ScreenCaptureResult Draw(Picture picture, ScreenFrame? recycled)
    {
        try
        {
            if (_drawer != null && _drawerNode != picture.RenderNode) CloseDrawer();
            if (_drawer == null)
            {
                if (!_openingDrawer.TryBegin()) return ScreenCaptureResult.LostBecause(UnavailableReason.GpuUnsupported);
                _drawer = _openDrawer(picture.RenderNode);
                _drawerNode = picture.RenderNode;
            }
            var frame = _drawer.Draw(picture, recycled);
            _lastProblem = null;
            return ScreenCaptureResult.New(frame);
        }
        catch (Exception ex)
        {
            // A driver reset makes everything opened before it unusable.
            CloseDrawer();
            return Problem(UnavailableReason.GpuUnsupported, $"drawing failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Asked many times a second, so the same problem is written once.</summary>
    private ScreenCaptureResult Problem(UnavailableReason reason, string text)
    {
        if (text != _lastProblem) _log.Warning($"Screen helper: {text}");
        _lastProblem = text;
        return ScreenCaptureResult.LostBecause(reason);
    }

    private void CloseDrawer()
    {
        var drawer = _drawer;
        _drawer = null;
        try { drawer?.Dispose(); }
        catch (Exception ex) { _log.Warning($"Screen helper: closing the graphics card failed: {ex.GetType().Name}: {ex.Message}"); }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            CloseDrawer();
            _client.Dispose();
        }
    }
}
