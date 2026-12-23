using System;
using Desktop.Services.Video;

namespace Desktop.Services.Interfaces;

/// <summary>Takes pictures of the current primary monitor, whatever its size is at that moment.</summary>
public interface IScreenCaptureService : IDisposable
{
    /// <summary>
    /// Takes a picture. A failure is reported as lost, never as a new or unchanged picture, and the
    /// first picture after a loss is always new.
    /// </summary>
    /// <param name="recycled">
    /// A frame the caller no longer needs. Its pixels may be overwritten and returned as the new frame.
    /// </param>
    ScreenCaptureResult Capture(ScreenFrame? recycled = null);
}
