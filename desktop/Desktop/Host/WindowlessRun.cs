using System;
using System.Linq;
using System.Threading.Tasks;
using Desktop.Services;
using Desktop.Services.Interfaces;

namespace Desktop.Host;

/// <summary>Runs the host alone, for a start with <c>--no-window</c> or <c>--login-screen</c>.</summary>
internal static class WindowlessRun
{
    public const string Argument = "--no-window";

    /// <summary>Allows only the screen, mouse and keyboard. There is no window either.</summary>
    public const string LoginScreenArgument = "--login-screen";

    public static bool IsRequested(string[] args) => args.Contains(Argument) || args.Contains(LoginScreenArgument);

    public static HostMode ModeFor(string[] args) =>
        args.Contains(LoginScreenArgument) ? HostMode.LoginScreen : HostMode.UserSession;

    /// <summary>
    /// Runs until the device is signed out or <paramref name="stop"/> completes, then releases
    /// everything. Returns the exit code: 0 only when it was asked to stop.
    /// </summary>
    public static async Task<int> RunAsync(DeviceHost host, ISingleInstance instance, LogService log, Task stop, HostMode mode)
    {
        var signedOut = new TaskCompletionSource<SignedOutReason>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.SignedOut += reason => signedOut.TrySetResult(reason);
        instance.OnActivationRequested(() =>
            log.Info("Another launch asked for a window; this copy runs without one, so nothing opens"));

        log.Info($"Started without a window, in {mode} mode");
        try
        {
            if (!host.Start())
            {
                log.Error("Exiting: nobody is signed in. Start the app normally and sign in first.");
                return 1;
            }

            if (await Task.WhenAny(stop, signedOut.Task) == stop)
            {
                log.Info("Exiting: asked to stop");
                return 0;
            }

            log.Error("Exiting: " + await signedOut.Task switch
            {
                SignedOutReason.DeviceRemoved => "this device was removed from the account",
                SignedOutReason.SignInRejected => "the sign-in is no longer accepted",
                _ => "signed out",
            });
            return 1;
        }
        finally
        {
            host.Shutdown();
        }
    }
}
