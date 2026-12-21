using System;
using System.Threading;
using ReControl.Desktop.Services.Audio;
using ReControl.Desktop.Services.Interfaces;

namespace ReControl.Desktop.Services;

/// <summary>
/// Fake <see cref="IAudioCaptureService"/> that emits a continuous 48 kHz mono PCM stream
/// on a 20 ms cadence — either an audible 440 Hz sine tone (default) or all-zero silence.
/// Ships in the PRODUCTION tree (not the test project): per D-08 it is a permanent,
/// explicit opt-in fallback that also doubles as the xUnit fixture for plan 44-04's tests.
/// It must never become an implicit default on a real machine — a silent fake-tone
/// fallback would mask ACAP-05's "audio unavailable" reporting.
/// </summary>
public sealed class FakeAudioCaptureService : IAudioCaptureService
{
    private const int SampleRateHz = 48000;
    private const int ChannelCount = 1;
    private const int FrameIntervalMs = 20;
    private const int SamplesPerFrame = SampleRateHz / 1000 * FrameIntervalMs; // 960
    private const int BytesPerFrame = SamplesPerFrame * 2; // 1920 (s16le mono)
    private const double ToneFrequencyHz = 440.0;
    private const double ToneAmplitude = short.MaxValue / 4.0;

    private readonly bool _silent;
    private readonly bool _unavailable;
    private readonly object _sync = new();
    private AudioCaptureStatus _status = AudioCaptureStatus.Off;

    private Timer? _timer;
    private long _phaseSampleIndex;

    /// <param name="silent">Emit all-zero PCM instead of the 440 Hz tone.</param>
    /// <param name="unavailable">
    /// Simulate a machine with no audio device: <see cref="Start"/> moves straight to
    /// <c>Unavailable(NoDevice)</c> and emits no frames. Lets the "audio unavailable" path be
    /// exercised end-to-end on machines without the real platform capture (Phase 45 R45-09).
    /// </param>
    public FakeAudioCaptureService(bool silent = false, bool unavailable = false)
    {
        _silent = silent;
        _unavailable = unavailable;
    }

    public int SampleRate => SampleRateHz;

    public int Channels => ChannelCount;

    public event Action<byte[], int>? OnAudioFrame;

    public event Action<AudioCaptureStatus>? StatusChanged;

    public AudioCaptureStatus Status
    {
        get { lock (_sync) return _status; }
    }

    /// <summary>True while the capture timer is running.</summary>
    public bool IsRunning { get; private set; }

    /// <summary>Total number of frames emitted since construction (across all Start/Stop cycles).</summary>
    public long FramesEmitted { get; private set; }

    public void Start()
    {
        AudioCaptureStatus next;
        lock (_sync)
        {
            if (_status.State != AudioCaptureState.Off) return;

            if (_unavailable)
            {
                next = AudioCaptureStatus.Unavailable(AudioUnavailableReason.NoDevice);
            }
            else
            {
                IsRunning = true;
                _timer = new Timer(OnTimerTick, null, dueTime: 0, period: FrameIntervalMs);
                next = AudioCaptureStatus.Capturing;
            }

            _status = next;
        }

        RaiseStatusChanged(next);
    }

    public void Stop()
    {
        lock (_sync)
        {
            if (_status.State == AudioCaptureState.Off) return;

            IsRunning = false;
            _timer?.Dispose();
            _timer = null;
            _status = AudioCaptureStatus.Off;
        }

        RaiseStatusChanged(AudioCaptureStatus.Off);
    }

    // Raised outside _sync (IAudioCaptureService contract) so handlers may call back in.
    private void RaiseStatusChanged(AudioCaptureStatus status)
    {
        try { StatusChanged?.Invoke(status); }
        catch { /* a faulty subscriber must not break Start/Stop */ }
    }

    public void Dispose()
    {
        Stop();
    }

    /// <summary>Test seam: current number of <see cref="OnAudioFrame"/> subscribers.</summary>
    internal int FrameSubscriberCount => OnAudioFrame?.GetInvocationList().Length ?? 0;

    internal long PhaseSampleIndex { get { lock (_sync) return _phaseSampleIndex; } }

    private void OnTimerTick(object? state) => EmitFrame();

    // Timer tick body; internal so tests can drive overlapping ticks directly.
    internal void EmitFrame()
    {
        try
        {
            byte[] buffer;

            // WR-02: timer callbacks can overlap, so generation, the phase counter and the
            // frame counter advance as one unit under _sync. The event is raised outside the
            // lock so a subscriber can never deadlock against Start()/Stop().
            lock (_sync)
            {
                if (!IsRunning) return;

                buffer = new byte[BytesPerFrame];

                if (!_silent)
                {
                    for (int i = 0; i < SamplesPerFrame; i++)
                    {
                        double t = _phaseSampleIndex / (double)SampleRateHz;
                        short sample = (short)(ToneAmplitude * Math.Sin(2 * Math.PI * ToneFrequencyHz * t));
                        buffer[i * 2] = (byte)(sample & 0xFF);
                        buffer[i * 2 + 1] = (byte)((sample >> 8) & 0xFF);
                        _phaseSampleIndex++;
                    }
                    // _phaseSampleIndex is never reset or wrapped to an inexact period — the
                    // tone frequency does not evenly divide the sample rate, so wrapping would
                    // itself introduce a phase discontinuity (an audible click). A 64-bit sample
                    // counter at 48 kHz has effectively unbounded headroom for a running session
                    // (centuries before overflow), so it simply keeps counting.
                }
                // silent mode: buffer is already all-zero.

                FramesEmitted++;
            }

            OnAudioFrame?.Invoke(buffer, buffer.Length);
        }
        catch
        {
            // Never let an exception escape the timer thread — it would take the process down.
        }
    }
}
