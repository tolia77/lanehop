using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;
using Desktop.AppStart;
using Desktop.Host;
using Desktop.Services;
using Desktop.Services.Interfaces;

namespace Desktop;

public partial class App : Application
{
    /// <summary>Null in the XAML previewer, like <see cref="SingleInstance"/>.</summary>
    public IServiceProvider? Services { get; init; }

    /// <summary>Tells this copy when another launch asks for its window.</summary>
    public ISingleInstance? SingleInstance { get; init; }

    private AppWindowManager? _windowManager;
    private ExitSignals? _exitSignals;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (Services is { } services && ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var host = services.GetRequiredService<DeviceHost>();
            // Raised by the tray's Quit and by the end of the user's session, once the exit is certain.
            desktop.Exit += (_, _) => host.Shutdown();

            var windowManager = new AppWindowManager(this, services, desktop);
            _windowManager = windowManager;
            _exitSignals = new ExitSignals(signal =>
            {
                services.GetRequiredService<LogService>().Info($"Exiting: {signal}");
                // Here rather than with the windows, so that it does not depend on them.
                host.Shutdown();
                windowManager.Quit();
            });

            windowManager.Start(startMinimized: desktop.Args?.Contains("--minimized") ?? false);
            SingleInstance?.OnActivationRequested(windowManager.BringToFront);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
