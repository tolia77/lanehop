using FluentAssertions;
using Desktop.Services;
using Desktop.Services.Interfaces;
using Desktop.Services.Video;
using Desktop.Tests.Services.Display;
using SIPSorcery.Net;

namespace Desktop.Tests.Services.Video;

/// <summary>
/// The peer connection can report "closed" on its own before webrtc.stop arrives. Teardown must
/// still wait for the frame in progress, or it disposes the encoder while the loop is using it.
/// </summary>
public class CaptureLoopTeardownTests
{
    private sealed class BlockingCapture : IScreenCaptureService
    {
        public ManualResetEventSlim InFrame { get; } = new();
        public ManualResetEventSlim Release { get; } = new();

        public ScreenCaptureResult Capture(ScreenFrame? recycled)
        {
            InFrame.Set();
            Release.Wait();
            return ScreenCaptureResult.Lost;
        }

        public void Dispose() { }
    }

    [Fact]
    public void A_late_connected_from_a_dropped_peer_does_not_start_the_loop()
    {
        var capture = new BlockingCapture();
        capture.Release.Set();
        var service = new WebRtcService(new LogService("error"), _ => Task.CompletedTask, new ChangingDisplay(), screenCapture: capture);
        using var dropped = new RTCPeerConnection(null);

        service.StartCaptureLoop(dropped);

        try { capture.InFrame.Wait(300).Should().BeFalse("that peer is no longer the current one"); }
        finally { service.Stop(); }
    }

    [Fact]
    public async Task Stop_waits_for_the_current_frame_after_the_peer_closed_first()
    {
        var capture = new BlockingCapture();
        var service = new WebRtcService(new LogService("error"), _ => Task.CompletedTask, new ChangingDisplay(), screenCapture: capture);
        service.StartCaptureLoop();
        capture.InFrame.Wait(5000).Should().BeTrue("the loop must be inside a frame");

        service.StopCaptureLoop(); // what the "closed" state change does
        var stop = Task.Run(service.Stop);

        try
        {
            (await Task.WhenAny(stop, Task.Delay(300))).Should().NotBe(stop, "a frame is still in progress");
        }
        finally
        {
            capture.Release.Set();
        }
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
