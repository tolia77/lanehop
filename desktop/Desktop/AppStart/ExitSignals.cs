using System;
using System.Runtime.InteropServices;

namespace Desktop.AppStart;

/// <summary>
/// Turns SIGTERM and SIGINT into a normal exit. Without this they end the process at once, and held
/// keys stay down.
/// </summary>
internal sealed class ExitSignals : IDisposable
{
    private readonly PosixSignalRegistration[] _registrations;

    /// <param name="exit">Called on a worker thread, for every signal.</param>
    public ExitSignals(Action<PosixSignal> exit)
    {
        void Handle(PosixSignalContext context)
        {
            context.Cancel = true;
            exit(context.Signal);
        }

        _registrations =
        [
            PosixSignalRegistration.Create(PosixSignal.SIGTERM, Handle),
            PosixSignalRegistration.Create(PosixSignal.SIGINT, Handle),
        ];
    }

    public void Dispose()
    {
        foreach (var registration in _registrations) registration.Dispose();
    }
}
