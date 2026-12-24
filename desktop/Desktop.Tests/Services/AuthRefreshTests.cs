using System.Net;
using Desktop.Services;
using Desktop.Tests.Host;
using Desktop.Tests.Services.Display;
using FluentAssertions;

namespace Desktop.Tests.Services;

/// <summary>Only a refusal means that the sign-in is over; a failing backend does not.</summary>
public sealed class AuthRefreshTests
{
    private static AuthService Auth(CableServer server) => new(
        new ApiClient($"http://127.0.0.1:{server.Port}", TestLog.Create()),
        new HostKit.FakeTokens { SignedIn = true }, TestLog.Create(), new HostKit.SystemInfo());

    [Fact]
    public async Task A_refusal_gives_false()
    {
        using var server = new CableServer { ApiStatus = HttpStatusCode.Unauthorized };

        (await Auth(server).RefreshTokensAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_failing_backend_throws()
    {
        using var server = new CableServer { ApiStatus = HttpStatusCode.BadGateway };

        await Auth(server).Invoking(a => a.RefreshTokensAsync()).Should().ThrowAsync<HttpRequestException>();
    }
}
