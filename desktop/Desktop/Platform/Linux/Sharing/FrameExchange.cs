using Desktop.Services.Video;

namespace Desktop.Platform.Linux.Sharing;

/// <summary>
/// Hands pictures from the one thread that writes them to the one that takes them, and reuses their
/// memory. Only the newest picture is kept.
/// </summary>
internal sealed class FrameExchange
{
    private readonly object _sync = new();
    private ScreenFrame? _newest, _writing, _spare;

    /// <summary>A frame that nobody else uses, until <see cref="EndWriting"/>.</summary>
    public ScreenFrame BeginWriting(int width, int height, int stride)
    {
        lock (_sync)
        {
            _writing = ScreenFrame.Reuse(_spare, width, height, stride);
            _spare = null;
            return _writing;
        }
    }

    public void EndWriting()
    {
        lock (_sync)
        {
            if (_newest != null) _spare = _newest;
            (_newest, _writing) = (_writing, null);
        }
    }

    /// <summary>The newest picture that was not taken yet, or null.</summary>
    /// <param name="recycled">
    /// Kept for writing if a picture is returned. A caller who did not get that picture passed on may
    /// offer the same frame again, when it is already in use here.
    /// </param>
    public ScreenFrame? Take(ScreenFrame? recycled)
    {
        lock (_sync)
        {
            if (_newest is not { } frame) return null;
            _newest = null;
            if (recycled != null && !ReferenceEquals(recycled, frame) && !ReferenceEquals(recycled, _writing))
                _spare = recycled;
            return frame;
        }
    }
}
