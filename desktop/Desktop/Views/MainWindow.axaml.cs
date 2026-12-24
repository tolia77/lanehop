using System;
using Avalonia.Controls;

namespace Desktop.Views;

public partial class MainWindow : Window
{
    private bool _isQuitting;

    public MainWindow()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Marks this window for actual closure. Without calling this,
    /// the X button hides the window to the system tray, or minimises it to the taskbar when
    /// <see cref="HasTray"/> says there is no tray to open it from.
    /// </summary>
    public void RequestQuit() => _isQuitting = true;

    /// <summary>Whether a tray icon can bring a hidden window back. Asked on each close.</summary>
    public Func<bool> HasTray { get; init; } = () => false;

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // The end of the user's session closes all windows; refusing would keep the user signed in.
        if (!_isQuitting && e.CloseReason is not (WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown))
        {
            e.Cancel = true;
            if (HasTray()) Hide();
            else WindowState = WindowState.Minimized;
        }
        base.OnClosing(e);
    }
}
