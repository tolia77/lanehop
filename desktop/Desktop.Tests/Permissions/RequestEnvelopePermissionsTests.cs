using System.Text.Json;
using FluentAssertions;
using Desktop.Models;
using Desktop.Services;
using Desktop.ViewModels;

namespace Desktop.Tests.Permissions;

public class RequestEnvelopePermissionsTests
{
    [Fact]
    public void Offer_KeepsTheGuestsPermissions_AfterTheMessageIsDisposed()
    {
        BaseRequest request;
        using (var message = JsonDocument.Parse("""
        {
            "command": "webrtc.offer",
            "payload": { "sdp": "v=0" },
            "permissions": { "see_screen": true, "files_read": false, "files_write": false, "access_clipboard": false }
        }
        """))
        {
            request = MainViewModel.ReadRequest(message.RootElement);
        }

        var permissions = WebRtcService.ParsePermissionsSnapshot(request.Permissions);

        permissions.SeeScreen.Should().BeTrue();
        permissions.FilesRead.Should().BeFalse();
        permissions.FilesWrite.Should().BeFalse();
        permissions.AccessClipboard.Should().BeFalse();
    }

    [Fact]
    public void CommandWithoutPermissions_LeavesThemUndefined()
    {
        using var message = JsonDocument.Parse("""{ "id": 7, "command": "mouse.move", "payload": { "x": 1 } }""");

        var request = MainViewModel.ReadRequest(message.RootElement);

        request.Id.Should().Be("7");
        request.Command.Should().Be("mouse.move");
        request.Payload.GetProperty("x").GetInt32().Should().Be(1);
        request.Permissions.ValueKind.Should().Be(JsonValueKind.Undefined);
    }
}
