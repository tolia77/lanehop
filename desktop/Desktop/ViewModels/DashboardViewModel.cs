using System;
using System.Threading;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Interfaces;

namespace Desktop.ViewModels;

/// <summary>
/// ViewModel for the Dashboard view. Displays connection status badge,
/// device identity (name, OS, IP), and session info (user email, uptime).
/// </summary>
public partial class DashboardViewModel : ViewModelBase, IDisposable
{
    private readonly ISystemInfoService _systemInfo;
    private readonly AuthService _auth;
    private readonly LogService _log;
    private readonly IDisplayBackend _display;
    private readonly Action<Action> _runOnUiThread;

    private DateTime? _connectedSince;
    private Timer? _uptimeTimer;

    [ObservableProperty]
    private IBrush _statusBrush = new SolidColorBrush(Color.Parse("#EF4444"));

    [ObservableProperty]
    private string _connectionStatusText = "Disconnected";

    [ObservableProperty]
    private string _deviceName = string.Empty;

    [ObservableProperty]
    private string _osInfo = string.Empty;

    [ObservableProperty]
    private string _localIp = string.Empty;

    [ObservableProperty]
    private string _userEmail = string.Empty;

    [ObservableProperty]
    private string _uptimeText = "0m";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDisplayNotice))]
    private string? _displayNoticeTitle;

    [ObservableProperty]
    private string? _displayNoticeReason;

    /// <summary>Whether the card offers to ask for the missing permission.</summary>
    [ObservableProperty]
    private bool _canRequestPermission;

    /// <summary>Whether to show the card saying why the screen or input is unavailable.</summary>
    public bool HasDisplayNotice => DisplayNoticeTitle != null;

    /// <remarks><paramref name="runOnUiThread"/> is a test seam; production leaves it out.</remarks>
    public DashboardViewModel(
        ISystemInfoService systemInfo,
        AuthService auth,
        LogService log,
        IDisplayBackend display,
        Action<Action>? runOnUiThread = null)
    {
        _systemInfo = systemInfo ?? throw new ArgumentNullException(nameof(systemInfo));
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _display = display ?? throw new ArgumentNullException(nameof(display));
        _runOnUiThread = runOnUiThread ?? (action => Dispatcher.UIThread.Post(action));

        // Initialize device identity. Platform name on the wire is lowercase
        // canonical ("linux"/"windows"); capitalise only for the user-facing label.
        DeviceName = _systemInfo.GetMachineName();
        var platform = _systemInfo.GetPlatformName();
        var platformLabel = platform.Length > 0 ? char.ToUpper(platform[0]) + platform[1..] : platform;
        OsInfo = $"{platformLabel} {_systemInfo.GetPlatformVersion()}";
        LocalIp = _systemInfo.GetLocalIpAddress();

        // Initialize user email from auth (may be null if restored from tokens)
        var email = _auth.GetUserEmail();
        UserEmail = !string.IsNullOrWhiteSpace(email) ? email : "Session active";

        _display.StatusChanged += OnDisplayStatusChanged;
        UpdateDisplayNotice();
    }

    private void OnDisplayStatusChanged() => _runOnUiThread(UpdateDisplayNotice);

    private void UpdateDisplayNotice()
    {
        var notice = DisplayStatusText.Describe(_display.ScreenStatus, _display.InputStatus);
        DisplayNoticeReason = notice?.Reason;
        DisplayNoticeTitle = notice?.Title;
        CanRequestPermission = _display.CanRequestPermission
            && (_display.ScreenStatus.Reason == UnavailableReason.PermissionRequired
                || _display.InputStatus.Reason == UnavailableReason.PermissionRequired);
    }

    [RelayCommand]
    private void RequestPermission() => _display.RequestPermission();

    /// <summary>
    /// Updates the connection status display. Called by MainViewModel with the host's state.
    /// </summary>
    /// <param name="connectedSince">Start of the connection, in UTC; the window may be newer.</param>
    public void UpdateConnectionStatus(bool connected, bool connecting, DateTime? connectedSince = null)
    {
        if (connected)
        {
            StatusBrush = new SolidColorBrush(Color.Parse("#22C55E"));
            ConnectionStatusText = "Connected";
            StartUptimeTimer(connectedSince ?? DateTime.UtcNow);
        }
        else if (connecting)
        {
            StatusBrush = new SolidColorBrush(Color.Parse("#EAB308"));
            ConnectionStatusText = "Connecting...";
        }
        else
        {
            StatusBrush = new SolidColorBrush(Color.Parse("#EF4444"));
            ConnectionStatusText = "Disconnected";
            StopUptimeTimer();
        }
    }

    private void StartUptimeTimer(DateTime connectedSince)
    {
        _connectedSince = connectedSince;
        UpdateUptimeDisplay();
        if (_uptimeTimer != null) return; // already running

        _uptimeTimer = new Timer(
            _ => Dispatcher.UIThread.Post(UpdateUptimeDisplay),
            null,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromSeconds(30));
    }

    private void StopUptimeTimer()
    {
        _uptimeTimer?.Dispose();
        _uptimeTimer = null;
        _connectedSince = null;
        UptimeText = "0m";
    }

    private void UpdateUptimeDisplay()
    {
        if (_connectedSince == null)
        {
            UptimeText = "0m";
            return;
        }

        var elapsed = DateTime.UtcNow - _connectedSince.Value;
        UptimeText = elapsed.TotalHours >= 1
            ? $"{(int)elapsed.TotalHours}h {elapsed.Minutes}m"
            : $"{Math.Max(1, elapsed.Minutes)}m";
    }

    public void Dispose()
    {
        // The backend is a singleton and would keep this transient view model alive.
        _display.StatusChanged -= OnDisplayStatusChanged;
        _uptimeTimer?.Dispose();
        _uptimeTimer = null;
    }
}
