using System.Threading.Tasks;
using ReControl.Desktop.Services;

namespace ReControl.Desktop.Commands.WebRtc;

/// <summary>
/// Handles audio.start command by enabling the WebRTC audio capture pump.
/// </summary>
public sealed class AudioStartCommand : IAppCommand
{
    private readonly WebRtcService _service;

    public AudioStartCommand(WebRtcService service)
    {
        _service = service;
    }

    public Task<object?> ExecuteAsync()
    {
        _service.SetAudioEnabled(true);
        return Task.FromResult<object?>(new { status = "ok" });
    }
}
