using System;
using Desktop.Services.Interfaces;
using Desktop.Services.Video;

namespace Desktop.Platform.Linux.Sharing;

/// <summary>Turns the pictures of open sharing into answers to capture attempts.</summary>
/// <param name="isInFront">Whether this user is in front of the screen; otherwise there is nothing of theirs to see.</param>
internal sealed class SharingScreen(ISharedDesktop desktop, Func<bool> isInFront) : IScreenCaptureService
{
    public ScreenCaptureResult Capture(ScreenFrame? recycled = null)
    {
        if (desktop.Failed || desktop.Ended || !isInFront()) return ScreenCaptureResult.Lost;
        if (desktop.Pictures.Take(recycled) is { } frame) return ScreenCaptureResult.New(frame);
        // The desktop sends nothing while nothing on the screen changes.
        return desktop.Pictures.HasStarted ? ScreenCaptureResult.Unchanged : ScreenCaptureResult.Lost;
    }

    /// <summary>The sharing is not its own.</summary>
    public void Dispose()
    {
    }
}
