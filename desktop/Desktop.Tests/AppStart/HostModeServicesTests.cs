using Desktop.AppStart;
using Desktop.Commands;
using Desktop.Host;
using Desktop.Models;
using Desktop.Services;
using Desktop.Services.Clipboard;
using Desktop.Services.Display;
using Desktop.Services.Files;
using Desktop.Services.Interfaces;
using Desktop.Tests.Clipboard;
using Desktop.Tests.Commands.Fakes;
using Desktop.Tests.Host;
using Desktop.Tests.Services.Display;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace Desktop.Tests.AppStart;

/// <summary>The services as the app builds them: the mode reaches the ones that apply it.</summary>
public sealed class HostModeServicesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("desktop-tests-").FullName;
    private int _realClipboards;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private ServiceProvider Build(HostMode mode) => ServiceCollectionExtensions.BuildApplicationServices(
        new AppConfig { ApiBaseUrl = "http://127.0.0.1:1", WsUrl = "ws://127.0.0.1:1/cable" }, mode, services =>
        {
            services.AddSingleton<ITokenStorageService, HostKit.FakeTokens>();
            services.AddSingleton<ISystemInfoService, HostKit.SystemInfo>();
            services.AddSingleton<IPowerService, FakePowerService>();
            services.AddSingleton<IDisplayBackend, ChangingDisplay>();
            services.AddSingleton<ISystemClipboard>(_ =>
            {
                _realClipboards++;
                return new FakeClipboard();
            });
            // Never the user's own files.
            services.AddSingleton(TestLog.Create());
            services.AddSingleton(sp => new AllowlistService(
                sp.GetRequiredService<LogService>(), Path.Combine(_dir, "allowlist.json")));
            services.AddSingleton(new ClipboardSettingsStore(Path.Combine(_dir, "clipboard.json")));
        });

    [Fact]
    public async Task At_the_login_screen_commands_are_refused_and_the_real_clipboard_is_never_created()
    {
        await using var services = Build(HostMode.LoginScreen);
        services.GetRequiredService<DeviceHost>();
        var dispatcher = services.GetRequiredService<CommandDispatcher>();

        await dispatcher.HandleRequestAsync(new BaseRequest { Command = "power.lock" });

        ((FakePowerService)services.GetRequiredService<IPowerService>()).Calls.Should().BeEmpty();
        dispatcher.WebRtcForTest.Permissions.FilesRead.Should().BeFalse();
        services.GetRequiredService<ClipboardSyncService>().Status
            .Should().Be(CapabilityStatus.Unavailable(UnavailableReason.LoginScreen));
        _realClipboards.Should().Be(0);
    }

    [Fact]
    public async Task In_a_user_session_everything_is_offered()
    {
        await using var services = Build(HostMode.UserSession);
        services.GetRequiredService<DeviceHost>();
        var dispatcher = services.GetRequiredService<CommandDispatcher>();

        await dispatcher.HandleRequestAsync(new BaseRequest { Command = "power.lock" });

        ((FakePowerService)services.GetRequiredService<IPowerService>()).Calls.Should().Equal("lock");
        dispatcher.WebRtcForTest.Permissions.FilesRead.Should().BeTrue();
        services.GetRequiredService<ISystemClipboard>().Should().BeOfType<FakeClipboard>();
        _realClipboards.Should().Be(1);
    }
}
