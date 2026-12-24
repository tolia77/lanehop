using System.Runtime.InteropServices;
using Desktop.AppStart;
using FluentAssertions;

namespace Desktop.Tests.AppStart;

public sealed class ExitSignalsTests
{
    private const int SigTerm = 15;

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int SendSignal(int processId, int signal);

    /// <summary>Sends the signal to the test process itself: without the class it would end here.</summary>
    /// <remarks>Not SIGINT: a shell makes the programs it runs in the background ignore that one.</remarks>
    [Fact]
    public async Task A_signal_asks_for_an_exit_and_does_not_end_the_process()
    {
        if (OperatingSystem.IsWindows()) return; // no such signals there

        var received = new TaskCompletionSource<PosixSignal>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var signals = new ExitSignals(s => received.TrySetResult(s));

        SendSignal(Environment.ProcessId, SigTerm).Should().Be(0);

        (await received.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(PosixSignal.SIGTERM);
    }
}
