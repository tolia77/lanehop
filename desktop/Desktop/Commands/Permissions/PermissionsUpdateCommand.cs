using System.Text.Json;
using System.Threading.Tasks;
using Desktop.Services;

namespace Desktop.Commands.Permissions;

/// <summary>
/// Applies a permissions snapshot pushed from the backend on owner-side
/// edits. Backend payload shape:
///   { recipient_user_id: "...", permissions: { see_screen: true, ... } }
/// Only one viewer is connected at a time, and the update reaches the device
/// whoever that is, so WebRtcService ignores one that is for somebody else.
/// </summary>
public sealed class PermissionsUpdateCommand : IAppCommand
{
    private readonly WebRtcService _service;
    private readonly JsonElement _permissionsElement;
    private readonly string? _recipientId;

    public PermissionsUpdateCommand(WebRtcService service, JsonElement permissionsElement, string? recipientId)
    {
        _service = service;
        _permissionsElement = permissionsElement;
        _recipientId = recipientId;
    }

    public async Task<object?> ExecuteAsync()
    {
        await _service.UpdatePermissionsAsync(
            WebRtcService.ParsePermissionsSnapshot(_permissionsElement), _recipientId);
        return null;
    }
}
