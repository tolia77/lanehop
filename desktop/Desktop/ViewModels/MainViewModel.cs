using System;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Desktop.Host;
using Desktop.Services;

namespace Desktop.ViewModels;

/// <summary>
/// ViewModel for the main window. Manages sidebar navigation between Dashboard/Settings/Logs views
/// and shows the state of the <see cref="DeviceHost"/>, which works the same without a window.
/// </summary>
public partial class MainViewModel : ViewModelBase, IDisposable
{
    private readonly DeviceHost _host;
    private readonly DashboardViewModel _dashboardViewModel;
    private readonly SettingsViewModel _settingsViewModel;
    private readonly LogsViewModel _logsViewModel;

    [ObservableProperty]
    private ViewModelBase _currentPage;

    [ObservableProperty]
    private int _selectedNavIndex;

    [ObservableProperty]
    private string _connectionStatus = "Disconnected";

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty]
    private string _deviceId = string.Empty;

    public MainViewModel(
        AuthService authService,
        DeviceHost host,
        DashboardViewModel dashboardViewModel,
        SettingsViewModel settingsViewModel,
        LogsViewModel logsViewModel)
    {
        ArgumentNullException.ThrowIfNull(authService);
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _dashboardViewModel = dashboardViewModel ?? throw new ArgumentNullException(nameof(dashboardViewModel));
        _settingsViewModel = settingsViewModel ?? throw new ArgumentNullException(nameof(settingsViewModel));
        _logsViewModel = logsViewModel ?? throw new ArgumentNullException(nameof(logsViewModel));

        _host.ConnectionChanged += OnConnectionChanged;
        ShowConnection();

        // Wire SettingsViewModel logout
        _settingsViewModel.LogoutRequested += () => _ = LogoutAsync();

        // Display device ID
        DeviceId = authService.GetDeviceId() ?? "Unknown";

        // Default to Dashboard
        _currentPage = _dashboardViewModel;
        _selectedNavIndex = 0;
    }

    partial void OnSelectedNavIndexChanged(int value)
    {
        CurrentPage = value switch
        {
            0 => _dashboardViewModel,
            1 => _settingsViewModel,
            2 => _logsViewModel,
            _ => _dashboardViewModel
        };
    }

    private void OnConnectionChanged() => Dispatcher.UIThread.Post(ShowConnection);

    private void ShowConnection()
    {
        var connection = _host.Connection;
        IsConnected = connection == HostConnection.Connected;
        ConnectionStatus = connection switch
        {
            HostConnection.Connected => "Connected",
            HostConnection.Connecting => "Connecting...",
            HostConnection.Reconnecting => "Reconnecting...",
            _ => "Disconnected"
        };
        _dashboardViewModel.UpdateConnectionStatus(
            IsConnected,
            connecting: connection is HostConnection.Connecting or HostConnection.Reconnecting,
            _host.ConnectedSince);
    }

    [RelayCommand]
    private Task LogoutAsync() => _host.SignOutAsync();

    /// <summary>
    /// Stops listening to the host and disposes the dashboard, which listens to the display backend.
    /// Both outlive the window and would keep this view model alive.
    /// </summary>
    public void Dispose()
    {
        _host.ConnectionChanged -= OnConnectionChanged;
        _dashboardViewModel.Dispose();
    }
}
