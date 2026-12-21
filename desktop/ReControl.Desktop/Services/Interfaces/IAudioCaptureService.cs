using System;
using ReControl.Desktop.Services.Audio;

namespace ReControl.Desktop.Services.Interfaces;

/// <summary>
/// Platform-agnostic audio capture interface.
/// Unlike <see cref="IScreenCaptureService"/> (poll-model, called on WebRtcService's own
/// capture-loop timer), audio capture is push-model: the OS delivers PCM on its own
/// schedule via <see cref="OnAudioFrame"/>, driven by the capture callback thread.
/// </summary>
/// <remarks>
/// PCM contract that every implementation (fake or real) must honor:
/// <list type="bullet">
/// <item>The buffer carries signed 16-bit little-endian interleaved PCM.</item>
/// <item>The handler must not retain the buffer after returning — implementations are
/// free to reuse it for the next frame.</item>
/// <item><see cref="Start"/> and <see cref="Stop"/> must be idempotent.</item>
/// <item>Implementations must never let an exception escape onto the OS callback thread.</item>
/// </list>
/// </remarks>
public interface IAudioCaptureService : IDisposable
{
    /// <summary>Sample rate of the captured PCM, in Hz (commonly 44100/48000).</summary>
    int SampleRate { get; }

    /// <summary>Number of interleaved channels captured (1 or 2).</summary>
    int Channels { get; }

    /// <summary>
    /// Raised by the OS callback whenever a new PCM frame is available.
    /// The first argument is the buffer of signed 16-bit little-endian interleaved PCM;
    /// the second argument is the count of VALID bytes in that buffer, which may be less
    /// than <c>buffer.Length</c>.
    /// </summary>
    event Action<byte[], int>? OnAudioFrame;

    /// <summary>
    /// Current capture status: <see cref="AudioCaptureStatus.Off"/> before <see cref="Start"/>
    /// and after <see cref="Stop"/>; otherwise capturing or unavailable with a reason.
    /// </summary>
    AudioCaptureStatus Status { get; }

    /// <summary>
    /// Raised on every status transition. Never raised while the implementation holds its
    /// own internal lock, so handlers may call back into the service.
    /// </summary>
    event Action<AudioCaptureStatus>? StatusChanged;

    /// <summary>
    /// Starts capture. Idempotent — calling while already running is a no-op. Never throws and
    /// returns within a bounded time (~3 s); failure is reported through <see cref="Status"/>.
    /// </summary>
    void Start();

    /// <summary>Stops capture. Idempotent — no further <see cref="OnAudioFrame"/> events fire after this returns.</summary>
    void Stop();
}
