using System.Threading.Tasks;
using ReControl.Desktop.Services;

namespace ReControl.Desktop.Commands.WebRtc;

/// <summary>
/// Handles audio.stop command by disabling the WebRTC audio capture pump.
/// </summary>
public sealed class AudioStopCommand : IAppCommand
{
    private readonly WebRtcService _service;

    public AudioStopCommand(WebRtcService service)
    {
        _service = service;
    }

    public Task<object?> ExecuteAsync()
    {
        _service.SetAudioEnabled(false);
        return Task.FromResult<object?>(new { status = "ok" });
    }
}
