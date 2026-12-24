using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Desktop.AppStart;
using Desktop.Commands;
using Desktop.Models;
using Desktop.Protocol.Generated;
using Desktop.Services;
using Desktop.Services.Clipboard;
using Desktop.Services.Display;
using Desktop.Services.Files;
using Desktop.Services.Interfaces;
using Desktop.Tests.Clipboard;
using Desktop.Tests.Commands.Fakes;
using Desktop.Tests.Services.Display;
using Desktop.ViewModels;
using Desktop.Views;
using Desktop.WebSocket;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace Desktop.Tests.AppStart;

/// <summary>
/// Runs apart from every other test: it takes over the process-wide UI thread, which other tests
/// expect to be idle.
/// </summary>
[CollectionDefinition(nameof(StartupTests), DisableParallelization = true)]
public sealed class StartupCollection;

/// <summary>
/// The real start sequence on the real desktop lifetime, with no visible screen: which window shows,
/// and whether the clipboard is watched.
/// </summary>
[Collection(nameof(StartupTests))]
public sealed class StartupTests : IDisposable
{
    /// <summary>The app's own styles on the desktop lifetime, without its start-up work.</summary>
    public sealed class StylesOnlyApp : App
    {
        public override void RegisterServices()
        {
            // Avalonia accepts a lifetime only until the app is initialised.
            ApplicationLifetime = new ClassicDesktopStyleApplicationLifetime();
            base.RegisterServices();
        }

        public override void OnFrameworkInitializationCompleted()
        {
        }
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("desktop-tests-").FullName;
    private readonly LogService _log = TestLog.Create();
    private Task<bool> _tray = Task.FromResult(true);
    private Action? _launchAgain;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private ServiceProvider Services(bool signedIn, IClipboardWatcher watcher)
    {
        var services = new ServiceCollection();
        services.AddSingleton(_log);
        services.AddSingleton(watcher);
        services.AddSingleton(new ClipboardLoopGate(new SystemClock()));
        services.AddSingleton(new ClipboardSettingsStore(Path.Combine(_dir, "clipboard.json")));
        services.AddSingleton<ClipboardSyncService>();
        services.AddSingleton<ITokenStorageService>(new Tokens(signedIn));
        services.AddSingleton<ISystemInfoService, FakeSystemInfo>();
        services.AddSingleton<IAutoStartService, NoAutoStart>();
        services.AddSingleton<ITrayAvailability>(new Tray(_tray));
        services.AddSingleton<ITerminalService, FakeTerminalService>();
        services.AddSingleton<IDisplayBackend, ChangingDisplay>();
        services.AddSingleton<InputStateTracker>();
        services.AddSingleton(_ => new AllowlistService(_log, Path.Combine(_dir, "allowlist.json")));
        services.AddSingleton(new ApiClient("http://localhost", _log));
        services.AddSingleton<AuthService>();
        services.AddSingleton(new AppConfig());
        // Without a token the socket stays closed.
        services.AddSingleton(_ => new WebSocketClient(
            _log, "ws://localhost", () => Task.FromResult<string?>(null), () => Task.FromResult(false)));
        services.AddSingleton(sp => new CommandDispatcher(
            new CommandJsonParser(), _log, _ => Task.CompletedTask, sp.GetRequiredService<ITerminalService>(),
            new ProcessService(_log), new FakePowerService(), new FakeKeyboardService(), new FakeMouseService(),
            sp.GetRequiredService<InputStateTracker>(), sp.GetRequiredService<AllowlistService>(),
            sp.GetRequiredService<IDisplayBackend>()));
        services.AddTransient<LoginViewModel>();
        services.AddTransient(sp => new DashboardViewModel(
            sp.GetRequiredService<ISystemInfoService>(), sp.GetRequiredService<AuthService>(), _log,
            sp.GetRequiredService<IDisplayBackend>()));
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<LogsViewModel>();
        services.AddTransient<MainViewModel>();
        return services.BuildServiceProvider();
    }

    /// <summary>Starts the app as App does, runs <paramref name="check"/> once it is up, then quits.</summary>
    private async Task RunAsync(
        bool signedIn,
        bool startMinimized,
        IClipboardWatcher watcher,
        Func<ServiceProvider, ClassicDesktopStyleApplicationLifetime, Task> check)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(StylesOnlyApp));
        await session.Dispatch(() =>
        {
            using var services = Services(signedIn, watcher);
            using var lifetime = (ClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
            using var manager = new AppWindowManager(Application.Current!, services, lifetime);
            Exception? failure = null;

            manager.Start(startMinimized);
            _launchAgain = manager.BringToFront;
            Dispatcher.UIThread.Post(async () =>
            {
                try { await check(services, lifetime); }
                catch (Exception ex) { failure = ex; }
                finally { TrayItem("Quit").Command!.Execute(null); }
            }, DispatcherPriority.Background);
            lifetime.Start([]);

            if (failure is not null) throw new InvalidOperationException("Check failed", failure);
        }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static NativeMenuItem TrayItem(string header) =>
        TrayIcon.GetIcons(Application.Current!)![^1].Menu!.Items.OfType<NativeMenuItem>().Single(i => i.Header == header);

    /// <summary>Raises an event of the app's own classes, which only they can do.</summary>
    private static void Raise<T>(T source, string eventName, params object[] args) =>
        ((Delegate)typeof(T).GetField(eventName, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(source)!)
        .DynamicInvoke(args);

    private static ClipboardSetEnvelope Received(string text) => new()
    {
        Kind = SetEnvelopeKind.Set,
        Content = text,
        ContentHash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)).AsSpan(0, 8)).ToLowerInvariant(),
        OriginId = "browser-1",
        Seq = 1,
        Ts = 1,
    };

    [Fact]
    public async Task Minimised_start_shows_no_window_and_syncs_the_clipboard_both_ways()
    {
        var watcher = new FakeClipboardWatcher();
        await RunAsync(signedIn: true, startMinimized: true, watcher, async (services, lifetime) =>
        {
            var window = lifetime.MainWindow.Should().BeOfType<MainWindow>().Subject;
            window.IsVisible.Should().BeFalse();
            lifetime.Windows.Should().NotContain(w => w.IsVisible);
            watcher.StartCalls.Should().Be(1);

            // Both paths use the hidden window's clipboard.
            var sync = services.GetRequiredService<ClipboardSyncService>();
            var sent = new List<object>();
            sync.TestSendOverride = envelope => { sent.Add(envelope); return true; };

            await window.Clipboard!.SetTextAsync("copied on the device");
            sync.TestAttachChannelMock("device-1");
            await sync.SessionStartPushTask;
            sent.OfType<ClipboardSetEnvelope>().Should().ContainSingle()
                .Which.Content.Should().Be("copied on the device");

            await sync.ReceiveSetAsync(Received("copied in the browser"));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            (await window.Clipboard.TryGetTextAsync()).Should().Be("copied in the browser");

            window.IsVisible.Should().BeFalse();
        });
    }

    [Fact]
    public async Task Tray_opens_the_window_after_a_minimised_start()
    {
        var watcher = new FakeClipboardWatcher();
        await RunAsync(signedIn: true, startMinimized: true, watcher, async (_, lifetime) =>
        {
            TrayItem("Show/Hide").Command!.Execute(null);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            lifetime.MainWindow!.IsVisible.Should().BeTrue();
            watcher.StartCalls.Should().Be(1);
        });
    }

    [Fact]
    public async Task Minimised_start_without_a_tray_puts_the_window_in_the_taskbar()
    {
        var tray = new TaskCompletionSource<bool>();
        _tray = tray.Task;
        await RunAsync(signedIn: true, startMinimized: true, new FakeClipboardWatcher(), async (_, lifetime) =>
        {
            lifetime.MainWindow!.IsVisible.Should().BeFalse();

            tray.SetResult(false);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            lifetime.MainWindow.IsVisible.Should().BeTrue();
            lifetime.MainWindow.WindowState.Should().Be(WindowState.Minimized);
        });
    }

    [Fact]
    public async Task Signing_out_while_looking_for_a_tray_leaves_only_the_sign_in_window()
    {
        var tray = new TaskCompletionSource<bool>();
        _tray = tray.Task;
        await RunAsync(signedIn: true, startMinimized: true, new FakeClipboardWatcher(), async (_, lifetime) =>
        {
            var main = lifetime.MainWindow.Should().BeOfType<MainWindow>().Subject;
            Raise((MainViewModel)main.DataContext!, nameof(MainViewModel.LogoutRequested));

            tray.SetResult(false);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            lifetime.Windows.Where(w => w.IsVisible).Should().ContainSingle().Which.Should().BeOfType<LoginWindow>();
        });
    }

    [Fact]
    public async Task Losing_the_connection_releases_held_keys_and_buttons()
    {
        await RunAsync(signedIn: true, startMinimized: false, new FakeClipboardWatcher(), (services, _) =>
        {
            var tracker = services.GetRequiredService<InputStateTracker>();
            var display = services.GetRequiredService<IDisplayBackend>();
            tracker.KeyDown(0x10, display.Keyboard);
            tracker.KeyDown(0x41, display.Keyboard);
            tracker.MouseDown(0, display.Mouse);

            Raise(services.GetRequiredService<WebSocketClient>(), nameof(WebSocketClient.ConnectionStatusChanged), false);

            ((FakeKeyboardService)display.Keyboard).KeyUpCalls.Should().BeEquivalentTo(new ushort[] { 0x10, 0x41 });
            ((FakeMouseService)display.Mouse).MouseUpCalls.Should().Equal(0);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task Tray_opens_a_minimised_window_at_normal_size()
    {
        await RunAsync(signedIn: true, startMinimized: false, new FakeClipboardWatcher(), (_, lifetime) =>
        {
            lifetime.MainWindow!.WindowState = WindowState.Minimized;

            TrayItem("Show/Hide").Command!.Execute(null);
            lifetime.MainWindow.IsVisible.Should().BeTrue();
            lifetime.MainWindow.WindowState.Should().Be(WindowState.Normal);

            TrayItem("Show/Hide").Command!.Execute(null);
            lifetime.MainWindow.IsVisible.Should().BeFalse();
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task A_window_that_is_already_open_is_not_minimised()
    {
        var tray = new TaskCompletionSource<bool>();
        _tray = tray.Task;
        await RunAsync(signedIn: true, startMinimized: true, new FakeClipboardWatcher(), async (_, lifetime) =>
        {
            TrayItem("Show/Hide").Command!.Execute(null);

            tray.SetResult(false);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            lifetime.MainWindow!.IsVisible.Should().BeTrue();
            lifetime.MainWindow.WindowState.Should().Be(WindowState.Normal);
        });
    }

    [Fact]
    public async Task Normal_start_shows_the_window()
    {
        var watcher = new FakeClipboardWatcher();
        await RunAsync(signedIn: true, startMinimized: false, watcher, (_, lifetime) =>
        {
            lifetime.MainWindow.Should().BeOfType<MainWindow>().Which.IsVisible.Should().BeTrue();
            watcher.StartCalls.Should().Be(1);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task Closing_the_window_hides_it_to_the_tray()
    {
        await RunAsync(signedIn: true, startMinimized: false, new FakeClipboardWatcher(), (_, lifetime) =>
        {
            lifetime.MainWindow!.Close();

            lifetime.MainWindow.IsVisible.Should().BeFalse();
            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Closing_the_window_keeps_it_in_the_taskbar_without_a_known_tray(bool stillLooking)
    {
        _tray = stillLooking ? new TaskCompletionSource<bool>().Task : Task.FromResult(false);
        await RunAsync(signedIn: true, startMinimized: false, new FakeClipboardWatcher(), (_, lifetime) =>
        {
            lifetime.MainWindow!.Close();

            lifetime.MainWindow.IsVisible.Should().BeTrue();
            lifetime.MainWindow.WindowState.Should().Be(WindowState.Minimized);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task Closing_the_window_hides_it_once_a_late_tray_appears()
    {
        var tray = new TaskCompletionSource<bool>();
        _tray = tray.Task;
        await RunAsync(signedIn: true, startMinimized: false, new FakeClipboardWatcher(), (_, lifetime) =>
        {
            tray.SetResult(true);
            lifetime.MainWindow!.Close();

            lifetime.MainWindow.IsVisible.Should().BeFalse();
            return Task.CompletedTask;
        });
    }

    /// <summary>A second launch, as the running copy sees it: a call from another thread.</summary>
    private async Task LaunchAgainAsync()
    {
        await Task.Run(_launchAgain!);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    [Fact]
    public async Task A_second_launch_opens_a_hidden_window()
    {
        await RunAsync(signedIn: true, startMinimized: true, new FakeClipboardWatcher(), async (_, lifetime) =>
        {
            await LaunchAgainAsync();

            lifetime.MainWindow!.IsVisible.Should().BeTrue();
            lifetime.MainWindow.IsActive.Should().BeTrue();
        });
    }

    [Theory]
    [InlineData(WindowState.Minimized, WindowState.Normal)]
    [InlineData(WindowState.Maximized, WindowState.Maximized)]
    public async Task A_second_launch_restores_only_a_minimised_window(WindowState before, WindowState after)
    {
        await RunAsync(signedIn: true, startMinimized: false, new FakeClipboardWatcher(), async (_, lifetime) =>
        {
            lifetime.MainWindow!.WindowState = before;

            await LaunchAgainAsync();

            lifetime.MainWindow.IsVisible.Should().BeTrue();
            lifetime.MainWindow.WindowState.Should().Be(after);
        });
    }

    [Fact]
    public async Task A_second_launch_uses_the_open_sign_in_window()
    {
        await RunAsync(signedIn: false, startMinimized: false, new FakeClipboardWatcher(), async (_, lifetime) =>
        {
            var login = lifetime.MainWindow!;
            login.WindowState = WindowState.Minimized;

            await LaunchAgainAsync();

            lifetime.MainWindow.Should().BeSameAs(login);
            login.WindowState.Should().Be(WindowState.Normal);
        });
    }

    [Fact]
    public async Task A_second_launch_opens_a_new_sign_in_window_after_it_was_closed()
    {
        await RunAsync(signedIn: false, startMinimized: false, new FakeClipboardWatcher(), async (_, lifetime) =>
        {
            var closed = lifetime.MainWindow!;
            closed.Close();

            await LaunchAgainAsync();

            lifetime.MainWindow.Should().NotBeSameAs(closed)
                .And.Subject.Should().BeOfType<LoginWindow>().Which.IsVisible.Should().BeTrue();
        });
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task Signing_in_retries_a_failed_watcher_and_leaves_a_running_one_alone(
        bool firstOpenFails, int opensAfterSignIn)
    {
        var watcher = new OpenCountingWatcher(_log, firstOpenFails);
        await RunAsync(signedIn: false, startMinimized: true, watcher, async (_, lifetime) =>
        {
            var login = lifetime.MainWindow.Should().BeOfType<LoginWindow>().Subject;
            login.IsVisible.Should().BeTrue();
            watcher.Opens.Should().Be(1);
            watcher.Status.IsAvailable.Should().Be(!firstOpenFails);

            // What LoginViewModel does once the server accepts the password.
            Raise((LoginViewModel)login.DataContext!, nameof(LoginViewModel.LoginSucceeded));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            lifetime.MainWindow.Should().BeOfType<MainWindow>().Which.IsVisible.Should().BeTrue();
            watcher.Opens.Should().Be(opensAfterSignIn);
            watcher.Status.IsAvailable.Should().BeTrue();
        });
    }

    [Fact]
    public async Task A_watcher_that_throws_does_not_stop_the_app()
    {
        var watcher = new FakeClipboardWatcher { StartFailure = new InvalidOperationException("broken") };
        await RunAsync(signedIn: true, startMinimized: false, watcher, (_, lifetime) =>
        {
            lifetime.MainWindow!.IsVisible.Should().BeTrue();
            _log.Snapshot().Should().Contain(l => l.Contains("Clipboard watcher failed to start"));
            return Task.CompletedTask;
        });
    }

    /// <summary>The real start and retry rules, without a system clipboard.</summary>
    private sealed class OpenCountingWatcher(LogService log, bool firstOpenFails) : ClipboardWatcherBase(log)
    {
        public int Opens { get; private set; }

        protected override void OpenWatch()
        {
            Opens++;
            if (firstOpenFails && Opens == 1) throw new InvalidOperationException("not ready");
        }

        protected override void CloseWatch() { }
    }

    private sealed class Tray(Task<bool> answer) : ITrayAvailability
    {
        public Task<bool> WaitForTrayAsync() => answer;
    }

    private sealed class FakeSystemInfo : ISystemInfoService
    {
        public string GetPlatformName() => "linux";
        public string GetPlatformVersion() => "1";
        public string GetMachineName() => "machine";
        public string GetLocalIpAddress() => "127.0.0.1";
    }

    private sealed class NoAutoStart : IAutoStartService
    {
        public bool IsEnabled() => false;
        public void Enable() { }
        public void Disable() { }
    }

    private sealed class Tokens(bool signedIn) : ITokenStorageService
    {
        public void Save(TokenData data) { }
        public TokenData? Load() => signedIn ? new TokenData("user", "device", "a", "r") : null;
        public void Clear() { }
        public string? GetAccessToken() => null;
        public string? GetRefreshToken() => null;
        public string? GetDeviceId() => null;
        public string? GetUserId() => null;
    }
}
