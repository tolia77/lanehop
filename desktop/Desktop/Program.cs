using Avalonia;
using System;
using System.Linq;
using System.Threading.Tasks;
using Desktop.AppStart;
using Desktop.Host;
using Desktop.Platform;
using Desktop.Services;
using Desktop.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Desktop;

class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Before anything else starts: a second copy must not touch the settings or the connection.
        using var instance = PlatformServices.CreateSingleInstance(new LogService());
        if (!ShouldStart(instance, args)) return 0;

        var mode = WindowlessRun.ModeFor(args);
        var services = AppServices.Build(mode);
        return WindowlessRun.IsRequested(args)
            ? RunWithoutWindow(services, instance, mode)
            : BuildAvaloniaApp(services, instance).StartWithClassicDesktopLifetime(args);
    }

    internal static bool ShouldStart(ISingleInstance instance, string[] args)
    {
        if (instance.TryClaim()) return true;

        // These launches, such as autostart, have no window to show.
        if (!args.Contains("--minimized") && !WindowlessRun.IsRequested(args)) instance.ActivateRunningCopy();
        return false;
    }

    private static int RunWithoutWindow(IServiceProvider services, ISingleInstance instance, HostMode mode)
    {
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var signals = new ExitSignals(_ => stop.TrySetResult());

        // On a worker thread: this one is set up for a window, and nothing serves its messages here.
        return Task.Run(() => WindowlessRun.RunAsync(
            services.GetRequiredService<DeviceHost>(), instance, services.GetRequiredService<LogService>(), stop.Task, mode))
            .GetAwaiter().GetResult();
    }

    // The XAML previewer looks for this method, without parameters.
    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp(null, null);

    private static AppBuilder BuildAvaloniaApp(IServiceProvider? services, ISingleInstance? instance)
        => AppBuilder.Configure(() => new App { Services = services, SingleInstance = instance })
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
