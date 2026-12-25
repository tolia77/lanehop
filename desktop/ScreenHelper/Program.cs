using System.Runtime.InteropServices;
using HelperProtocol;

namespace ScreenHelper;

/// <summary>
/// Runs as root and hands the graphics buffers of the shown picture to the installed desktop app.
/// Opens no network connection and starts no process.
/// </summary>
internal static class Program
{
    private static int Main()
    {
        var access = new CallerCheck(HelperPaths.App, ActiveUser.Find);
        using var server = new HelperServer(
            HelperPaths.Socket, access.Check, () => new CardPictureSource(Console.WriteLine), Console.WriteLine);

        void Stop(PosixSignalContext context)
        {
            context.Cancel = true;
            server.Stop();
        }
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);

        server.Run();
        File.Delete(HelperPaths.Socket);
        return 0;
    }
}
