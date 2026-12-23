using Avalonia;
using System;
using System.Linq;
using Desktop.Platform;
using Desktop.Services;
using Desktop.Services.Interfaces;

namespace Desktop;

class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Before anything else starts: a second copy must not touch the settings or the connection.
        using var instance = PlatformServices.CreateSingleInstance(new LogService());
        if (!ShouldStart(instance, args)) return;

        BuildAvaloniaApp(instance).StartWithClassicDesktopLifetime(args);
    }

    internal static bool ShouldStart(ISingleInstance instance, string[] args)
    {
        if (instance.TryClaim()) return true;

        // A minimised launch, such as autostart, has no window to show.
        if (!args.Contains("--minimized")) instance.ActivateRunningCopy();
        return false;
    }

    // The XAML previewer looks for this method, without parameters.
    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp(null);

    private static AppBuilder BuildAvaloniaApp(ISingleInstance? instance)
        => AppBuilder.Configure(() => new App { SingleInstance = instance })
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
