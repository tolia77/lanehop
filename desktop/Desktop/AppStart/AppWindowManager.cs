using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Desktop.Models;
using Desktop.Services;
using Desktop.Services.Clipboard;
using Desktop.Services.Display;
using Desktop.ViewModels;
using Desktop.Views;
using Desktop.WebSocket;
using Desktop.Services.Interfaces;

namespace Desktop.AppStart;

public class AppWindowManager : IDisposable
{
    private readonly Application _app;
    private readonly IServiceProvider _services;
    private readonly IClassicDesktopStyleApplicationLifetime _desktop;
    
    private TrayIcon? _trayIcon;
    private NativeMenuItem? _statusMenuItem;
    private MainWindow? _mainWindow;
    private MainViewModel? _mainViewModel;
    private Task<bool> _trayFound = Task.FromResult(false);
    private DateTime _lastTrayClick = DateTime.MinValue;
    private const int DoubleClickThresholdMs = 500;

    public AppWindowManager(Application app, IServiceProvider services, IClassicDesktopStyleApplicationLifetime desktop)
    {
        _app = app;
        _services = services;
        _desktop = desktop;
        _desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
    }

    public void Start(bool startMinimized)
    {
        SetupTrayIcon();
        _trayFound = _services.GetRequiredService<ITrayAvailability>().WaitForTrayAsync();

        var auth = _services.GetRequiredService<AuthService>();
        var logService = _services.GetRequiredService<LogService>();

        // Here rather than with a window, so it runs whether or not one is shown.
        StartClipboardWatcher(logService);

        if (auth.HasStoredTokens())
        {
            if (startMinimized)
            {
                logService.Info("Started minimized to tray (stored tokens)");
                CreateMainWindowHidden();
            }
            else
            {
                logService.Info("Stored tokens found, showing main window");
                ShowMainWindow();
            }
        }
        else
        {
            if (startMinimized)
            {
                logService.Info("--minimized ignored: no stored tokens, login required");
            }
            else
            {
                logService.Info("No stored tokens, showing login window");
            }
            ShowLoginWindow();
        }
    }

    private void StartClipboardWatcher(LogService log)
    {
        try
        {
            _services.GetRequiredService<IClipboardWatcher>().Start();
        }
        catch (Exception ex)
        {
            log.Error("Clipboard watcher failed to start", ex);
        }
    }

    private void SetupTrayIcon()
    {
        _statusMenuItem = new NativeMenuItem("Status: Disconnected") { IsEnabled = false };

        _trayIcon = new TrayIcon
        {
            Icon = new WindowIcon(AssetLoader.Open(
                AssetUri("Assets/tray-disconnected.png"))),
            ToolTipText = "Lanehop – Disconnected",
            IsVisible = true,
            Menu = new NativeMenu
            {
                new NativeMenuItem("Show/Hide") { Command = new RelayCommand(ToggleMainWindow) },
                new NativeMenuItemSeparator(),
                _statusMenuItem,
                new NativeMenuItemSeparator(),
                new NativeMenuItem("Quit") { Command = new RelayCommand(QuitApplication) },
            }
        };

        _trayIcon.Clicked += OnTrayIconClicked;

        TrayIcon.SetIcons(_app, new TrayIcons { _trayIcon });
    }

    private void OnTrayIconClicked(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastTrayClick).TotalMilliseconds <= DoubleClickThresholdMs)
        {
            RestoreMainWindow();
            _lastTrayClick = DateTime.MinValue;
        }
        else
        {
            _lastTrayClick = now;
        }
    }

    private void ToggleMainWindow()
    {
        // A minimised window counts as visible, but the user does not see it.
        if (_mainWindow is not { IsVisible: true, WindowState: not WindowState.Minimized })
        {
            RestoreMainWindow();
        }
        else
        {
            _mainWindow.Hide();
        }
    }

    /// <summary>
    /// Shows whichever window the app is on, for a second launch. Safe to call from any thread.
    /// </summary>
    public void BringToFront() => Dispatcher.UIThread.Post(() =>
    {
        if (_mainWindow != null)
            RestoreMainWindow();
        else if (_desktop.MainWindow is LoginWindow { IsVisible: true } login)
            Restore(login);
        else
            // Closing the sign-in window leaves the app running without any window.
            ShowLoginWindow();
    });

    private void RestoreMainWindow()
    {
        if (_mainWindow != null) Restore(_mainWindow);
    }

    private static void Restore(Window window)
    {
        window.Show();
        // A maximised window stays maximised.
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    private void QuitApplication()
    {
        if (_mainWindow != null)
        {
            _mainWindow.RequestQuit();
            _mainWindow.Close();
            _mainWindow = null;
            _mainViewModel = null;
        }

        if (_trayIcon != null)
        {
            _trayIcon.IsVisible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        _desktop.Shutdown();
    }

    public void UpdateTrayStatus(bool isConnected, bool isConnecting)
    {
        if (_trayIcon == null) return;

        string iconPath;
        string statusText;

        if (isConnected)
        {
            iconPath = "Assets/tray-connected.png";
            statusText = "Connected";
        }
        else if (isConnecting)
        {
            iconPath = "Assets/tray-connecting.png";
            statusText = "Connecting...";
        }
        else
        {
            iconPath = "Assets/tray-disconnected.png";
            statusText = "Disconnected";
        }

        _trayIcon.Icon = new WindowIcon(AssetLoader.Open(AssetUri(iconPath)));
        _trayIcon.ToolTipText = $"Lanehop – {statusText}";
        if (_statusMenuItem != null)
            _statusMenuItem.Header = $"Status: {statusText}";
    }

    // avares:// URI for an asset in this assembly, without hard-coding the assembly name.
    private static Uri AssetUri(string path) =>
        new($"avares://{typeof(AppWindowManager).Assembly.GetName().Name}/{path}");

    public void HandleLogout()
    {
        if (_mainWindow != null)
        {
            var webSocket = _services.GetRequiredService<WebSocketClient>();
            webSocket.ConnectionStatusChanged -= OnWebSocketConnectionChanged;
            webSocket.ConnectionStatusChanged -= OnWebSocketDisconnectCleanup;
            webSocket.StatusMessage -= OnWebSocketStatusMessage;

            // Detach the outgoing view model's own socket handlers too. The auth-failure
            // path reaches HandleLogout without going through MainViewModel.LogoutAsync,
            // so without this the transient view model stays subscribed to the singleton
            // socket and the next ShowMainWindow adds a SECOND handler — every command
            // then runs twice, and one webrtc.offer produces two answers.
            _mainViewModel?.DetachWebSocketHandlers();

            _mainWindow.RequestQuit();
            _mainWindow.Close();
            _mainWindow = null;
            _mainViewModel = null;
        }

        UpdateTrayStatus(isConnected: false, isConnecting: false);
        ShowLoginWindow();
    }

    private void ShowLoginWindow()
    {
        var vm = _services.GetRequiredService<LoginViewModel>();
        var window = new LoginWindow { DataContext = vm };

        vm.LoginSucceeded += () =>
        {
            window.Close();
            // Retries a start that failed earlier; does nothing while already watching.
            StartClipboardWatcher(_services.GetRequiredService<LogService>());
            ShowMainWindow();
        };

        _desktop.MainWindow = window;
        window.Show();
    }

    private void ShowMainWindow()
    {
        var vm = _services.GetRequiredService<MainViewModel>();
        var window = new MainWindow { DataContext = vm, HasTray = HasTray };

        _mainWindow = window;
        _mainViewModel = vm;

        vm.LogoutRequested += HandleLogout;

        var webSocket = _services.GetRequiredService<WebSocketClient>();
        webSocket.ConnectionStatusChanged += OnWebSocketConnectionChanged;
        webSocket.ConnectionStatusChanged += OnWebSocketDisconnectCleanup;
        webSocket.StatusMessage += OnWebSocketStatusMessage;

        _desktop.MainWindow = window;
        window.Show();
    }

    private void CreateMainWindowHidden()
    {
        var vm = _services.GetRequiredService<MainViewModel>();
        var window = new MainWindow { DataContext = vm, HasTray = HasTray };

        _mainWindow = window;
        _mainViewModel = vm;

        vm.LogoutRequested += HandleLogout;

        var webSocket = _services.GetRequiredService<WebSocketClient>();
        webSocket.ConnectionStatusChanged += OnWebSocketConnectionChanged;
        webSocket.ConnectionStatusChanged += OnWebSocketDisconnectCleanup;
        webSocket.StatusMessage += OnWebSocketStatusMessage;

        // The lifetime shows whatever MainWindow holds when it starts, right after this returns.
        // Posting sets it after that. It must still be set: clipboard sync goes through it.
        Dispatcher.UIThread.Post(() =>
        {
            if (_mainWindow == window) _desktop.MainWindow = window;
        });

        _ = vm.InitializeAsync();
        _ = MinimiseToTaskbarWithoutTrayAsync(window);
    }

    /// <summary>False while still looking: the taskbar is always reachable, a missing tray is not.</summary>
    private bool HasTray() => _trayFound is { IsCompletedSuccessfully: true, Result: true };

    /// <summary>Without a tray icon nothing could open a hidden window, so it goes to the taskbar.</summary>
    private async Task MinimiseToTaskbarWithoutTrayAsync(MainWindow window)
    {
        if (await _trayFound) return;

        Dispatcher.UIThread.Post(() =>
        {
            // Gone after a sign-out, or already open.
            if (_mainWindow != window || window.IsVisible) return;
            window.ShowActivated = false;
            window.Show();
            // Only after Show: X11 ignores the state of a window that is not there yet.
            window.WindowState = WindowState.Minimized;
        });
    }

    private void OnWebSocketConnectionChanged(bool connected)
    {
        Dispatcher.UIThread.Post(() =>
        {
            UpdateTrayStatus(isConnected: connected, isConnecting: false);
        });
    }

    private void OnWebSocketDisconnectCleanup(bool connected)
    {
        if (!connected)
        {
            try
            {
                var terminal = _services.GetRequiredService<ITerminalService>();
                terminal.DisposeAllSessions();
            }
            catch (Exception ex)
            {
                var log = _services.GetRequiredService<LogService>();
                log.Warning($"Terminal cleanup on disconnect failed: {ex.Message}");
            }

            try
            {
                // Refused input never pressed anything, so there is nothing to release.
                var display = _services.GetRequiredService<IDisplayBackend>();
                if (display.InputStatus.IsAvailable)
                {
                    var inputTracker = _services.GetRequiredService<InputStateTracker>();
                    inputTracker.ReleaseAll(display.Keyboard, display.Mouse);
                }
            }
            catch (Exception ex)
            {
                var log = _services.GetRequiredService<LogService>();
                log.Warning($"Input cleanup on disconnect failed: {ex.Message}");
            }
        }
    }

    private void OnWebSocketStatusMessage(string message)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (message.StartsWith("Reconnecting"))
            {
                UpdateTrayStatus(isConnected: false, isConnecting: true);
            }
        });
    }

    public void Dispose()
    {
        _trayIcon?.Dispose();
    }
}