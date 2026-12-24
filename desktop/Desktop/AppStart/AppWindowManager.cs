using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Desktop.Host;
using Desktop.Services;
using Desktop.Services.Interfaces;
using Desktop.ViewModels;
using Desktop.Views;

namespace Desktop.AppStart;

/// <summary>
/// The tray icon and the windows of the <see cref="DeviceHost"/>. The host works without them, so a
/// window exists only once somebody needs to see one.
/// </summary>
public class AppWindowManager : IDisposable
{
    private readonly Application _app;
    private readonly IServiceProvider _services;
    private readonly IClassicDesktopStyleApplicationLifetime _desktop;
    private readonly DeviceHost _host;

    private TrayIcon? _trayIcon;
    private NativeMenuItem? _statusMenuItem;
    private MainWindow? _mainWindow;
    private MainViewModel? _mainViewModel;
    /// <summary>Whether the main window is the one to show, rather than the sign-in window.</summary>
    private bool _signedIn;
    private Task<bool> _trayFound = Task.FromResult(false);
    private bool _quitting;
    private DateTime _lastTrayClick = DateTime.MinValue;
    private const int DoubleClickThresholdMs = 500;

    public AppWindowManager(Application app, IServiceProvider services, IClassicDesktopStyleApplicationLifetime desktop)
    {
        _app = app;
        _services = services;
        _desktop = desktop;
        _host = services.GetRequiredService<DeviceHost>();
        _desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
    }

    public void Start(bool startMinimized)
    {
        SetupTrayIcon();
        _trayFound = _services.GetRequiredService<ITrayAvailability>().WaitForTrayAsync();

        var logService = _services.GetRequiredService<LogService>();

        _host.ConnectionChanged += OnConnectionChanged;
        _host.SignedOut += OnSignedOut;
        _signedIn = _host.Start();

        if (_signedIn)
        {
            if (startMinimized)
            {
                logService.Info("Started minimized to tray (stored tokens)");
                _ = MinimiseToTaskbarWithoutTrayAsync();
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
                new NativeMenuItem("Quit") { Command = new RelayCommand(Quit) },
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
        if (_signedIn)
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
        else if (_signedIn) Restore(CreateMainWindow());
    }

    private static void Restore(Window window)
    {
        window.Show();
        // A maximised window stays maximised.
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    /// <summary>Ends the app. Safe to call from any thread, and more than once.</summary>
    public void Quit()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Quit);
            return;
        }

        if (_quitting) return;
        _quitting = true;

        CloseMainWindow();

        if (_trayIcon != null)
        {
            _trayIcon.IsVisible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        _desktop.Shutdown();
    }

    private void OnConnectionChanged() => Dispatcher.UIThread.Post(UpdateTrayStatus);

    private void UpdateTrayStatus()
    {
        if (_trayIcon == null) return;

        var connection = _host.Connection;

        string iconPath;
        string statusText;

        if (connection == HostConnection.Connected)
        {
            iconPath = "Assets/tray-connected.png";
            statusText = "Connected";
        }
        else if (connection is HostConnection.Connecting or HostConnection.Reconnecting)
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

    private void OnSignedOut(SignedOutReason reason) => Dispatcher.UIThread.Post(() =>
    {
        if (_quitting) return;
        _signedIn = false;
        CloseMainWindow();
        ShowLoginWindow();
    });

    private void CloseMainWindow()
    {
        _mainViewModel?.Dispose();
        _mainViewModel = null;

        if (_mainWindow == null) return;
        _mainWindow.RequestQuit();
        _mainWindow.Close();
        _mainWindow = null;
    }

    private void ShowLoginWindow()
    {
        var vm = _services.GetRequiredService<LoginViewModel>();
        var window = new LoginWindow { DataContext = vm };

        vm.LoginSucceeded += () =>
        {
            window.Close();
            _host.Start();
            _signedIn = true;
            ShowMainWindow();
        };

        _desktop.MainWindow = window;
        window.Show();
    }

    private void ShowMainWindow() => CreateMainWindow().Show();

    private MainWindow CreateMainWindow()
    {
        var vm = _services.GetRequiredService<MainViewModel>();
        var window = new MainWindow { DataContext = vm, HasTray = HasTray };

        _mainWindow = window;
        _mainViewModel = vm;
        _desktop.MainWindow = window;
        return window;
    }

    /// <summary>False while still looking: the taskbar is always reachable, a missing tray is not.</summary>
    private bool HasTray() => _trayFound is { IsCompletedSuccessfully: true, Result: true };

    /// <summary>Without a tray icon nothing could open a window later, so one goes to the taskbar.</summary>
    private async Task MinimiseToTaskbarWithoutTrayAsync()
    {
        if (await _trayFound) return;

        Dispatcher.UIThread.Post(() =>
        {
            // Signed out meanwhile, or a window is already there.
            if (!_signedIn || _quitting || _mainWindow != null) return;
            var window = CreateMainWindow();
            window.ShowActivated = false;
            window.Show();
            // Only after Show: X11 ignores the state of a window that is not there yet.
            window.WindowState = WindowState.Minimized;
        });
    }

    public void Dispose()
    {
        _host.ConnectionChanged -= OnConnectionChanged;
        _host.SignedOut -= OnSignedOut;
        _trayIcon?.Dispose();
    }
}
