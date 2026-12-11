using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ReControl.Desktop.Services;
using ReControl.Desktop.Services.Audio;
using ReControl.Desktop.Services.Interfaces;

namespace ReControl.Desktop.Tests.Services.Audio;

/// <summary>Controllable capture double: frames only when the test calls <see cref="Emit"/>.</summary>
internal sealed class TestAudioCapture : IAudioCaptureService
{
    public int SampleRate { get; set; } = 48000;
    public int Channels { get; set; } = 1;
    public bool ThrowOnStart { get; set; }
    public bool ThrowOnStop { get; set; }
    public int StartCount { get; private set; }
    public int StopCount { get; private set; }

    public event Action<byte[], int>? OnAudioFrame;
    public event Action<AudioCaptureStatus>? StatusChanged;

    public AudioCaptureStatus Status { get; private set; } = AudioCaptureStatus.Off;

    public int FrameSubscriberCount => OnAudioFrame?.GetInvocationList().Length ?? 0;
    public int StatusSubscriberCount => StatusChanged?.GetInvocationList().Length ?? 0;

    public void Start()
    {
        StartCount++;
        if (ThrowOnStart) throw new InvalidOperationException("start boom");
        SetStatus(AudioCaptureStatus.Capturing);
    }

    public void Stop()
    {
        StopCount++;
        if (ThrowOnStop) throw new InvalidOperationException("stop boom");
        SetStatus(AudioCaptureStatus.Off);
    }

    public void SetStatus(AudioCaptureStatus status)
    {
        Status = status;
        StatusChanged?.Invoke(status);
    }

    public void Emit(int samples = 960)
    {
        var buffer = new byte[samples * 2];
        OnAudioFrame?.Invoke(buffer, buffer.Length);
    }

    public void Dispose() { }
}

/// <summary>Manually advanced millisecond clock.</summary>
internal sealed class ManualClock
{
    public long Now { get; set; } = 1_000_000;
    public void Advance(long ms) => Now += ms;
}

/// <summary>Records signaling sends and parses <c>webrtc.audio_status</c> payloads.</summary>
internal sealed class SignalRecorder
{
    private readonly ConcurrentQueue<string> _sent = new();

    public Task Send(string json)
    {
        _sent.Enqueue(json);
        return Task.CompletedTask;
    }

    public List<string> Statuses => _sent
        .Select(j => JsonDocument.Parse(j).RootElement)
        .Where(e => e.GetProperty("command").GetString() == "webrtc.audio_status")
        .Select(e =>
        {
            var p = e.GetProperty("payload");
            var state = p.GetProperty("state").GetString();
            return p.TryGetProperty("reason", out var r) ? $"{state}/{r.GetString()}" : state!;
        })
        .ToList();
}

/// <summary>A LogService writing to a temp dir, with every in-memory entry captured.</summary>
internal sealed class CapturedLog
{
    public LogService Log { get; }
    public ConcurrentQueue<string> Lines { get; } = new();

    public CapturedLog()
    {
        var dir = Path.Combine(Path.GetTempPath(), "recontrol-tests", Guid.NewGuid().ToString("N"));
        Log = new LogService("debug", dir);
        Log.LogAdded += (line, _) => Lines.Enqueue(line);
    }

    public int Count(string level) => Lines.Count(l => l.Contains($"[{level}]"));

    public IEnumerable<TimingEntry> Timings(string area, string evt) =>
        Log.PeekTimingForTest().Where(t => t.Area == area && t.Event == evt);
}
