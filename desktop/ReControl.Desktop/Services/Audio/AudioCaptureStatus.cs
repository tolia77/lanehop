namespace ReControl.Desktop.Services.Audio;

/// <summary>Lifecycle state of an <see cref="Interfaces.IAudioCaptureService"/>.</summary>
public enum AudioCaptureState
{
    Off,
    Capturing,
    Unavailable,
}

/// <summary>Why capture is <see cref="AudioCaptureState.Unavailable"/>. <see cref="None"/> otherwise.</summary>
public enum AudioUnavailableReason
{
    None,
    NoDevice,
    AudioServiceUnavailable,
    DeviceLost,
    UnsupportedFormat,
    StartTimeout,
    NotSupported,
    Error,
}

/// <summary>
/// Capture status relayed to the browser as <c>webrtc.audio_status</c>
/// (specs/001-audio-streaming/contracts/audio-commands.md). A reason is only meaningful
/// when the state is <see cref="AudioCaptureState.Unavailable"/>.
/// </summary>
public readonly record struct AudioCaptureStatus(AudioCaptureState State, AudioUnavailableReason Reason)
{
    public static AudioCaptureStatus Off { get; } = new(AudioCaptureState.Off, AudioUnavailableReason.None);

    public static AudioCaptureStatus Capturing { get; } = new(AudioCaptureState.Capturing, AudioUnavailableReason.None);

    public static AudioCaptureStatus Unavailable(AudioUnavailableReason reason) =>
        new(AudioCaptureState.Unavailable, reason == AudioUnavailableReason.None ? AudioUnavailableReason.Error : reason);

    /// <summary>Wire value of <see cref="State"/>: <c>off</c> · <c>capturing</c> · <c>unavailable</c>.</summary>
    public string WireState => State switch
    {
        AudioCaptureState.Capturing => "capturing",
        AudioCaptureState.Unavailable => "unavailable",
        _ => "off",
    };

    /// <summary>Wire value of <see cref="Reason"/>, or null unless the state is unavailable.</summary>
    public string? WireReason => State != AudioCaptureState.Unavailable ? null : Reason switch
    {
        AudioUnavailableReason.NoDevice => "no_device",
        AudioUnavailableReason.AudioServiceUnavailable => "audio_service_unavailable",
        AudioUnavailableReason.DeviceLost => "device_lost",
        AudioUnavailableReason.UnsupportedFormat => "unsupported_format",
        AudioUnavailableReason.StartTimeout => "start_timeout",
        AudioUnavailableReason.NotSupported => "not_supported",
        _ => "error",
    };
}
