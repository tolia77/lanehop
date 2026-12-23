using System.Runtime.InteropServices;
using Desktop.Native;
using Desktop.Platform.Linux;
using FluentAssertions;

namespace Desktop.Tests.Platform.Linux;

/// <summary>Needs no X server: the connections are made-up addresses that are only compared.</summary>
public sealed class X11ErrorGuardTests : IDisposable
{
    private const byte BadMatch = 8;
    private const int PreviousAnswer = 42;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ErrorHandler(IntPtr display, IntPtr error);

    private readonly IntPtr _savedPrevious = X11ErrorGuard.Previous;
    private readonly List<IntPtr> _forwarded = [];
    private readonly ErrorHandler _previous;

    public X11ErrorGuardTests()
    {
        _previous = (display, _) =>
        {
            _forwarded.Add(display);
            return PreviousAnswer;
        };
        X11ErrorGuard.Previous = Marshal.GetFunctionPointerForDelegate(_previous);
    }

    public void Dispose()
    {
        X11ErrorGuard.Previous = _savedPrevious;
        GC.KeepAlive(_previous);
    }

    private static int Raise(IntPtr display, byte code)
    {
        var error = Marshal.AllocHGlobal(Marshal.SizeOf<X11Interop.XErrorEvent>());
        try
        {
            Marshal.StructureToPtr(new X11Interop.XErrorEvent { display = display, error_code = code }, error, false);
            return X11ErrorGuard.Handle(display, error);
        }
        finally
        {
            Marshal.FreeHGlobal(error);
        }
    }

    [Fact]
    public void An_error_on_a_watched_connection_is_recorded_and_taken_once()
    {
        IntPtr ours = 0x1001;
        X11ErrorGuard.Register(ours);
        X11ErrorGuard.TakeError(ours).Should().Be(0);

        Raise(ours, BadMatch).Should().Be(0);

        _forwarded.Should().BeEmpty();
        X11ErrorGuard.TakeError(ours).Should().Be(BadMatch);
        X11ErrorGuard.TakeError(ours).Should().Be(0);
    }

    [Fact]
    public void An_error_on_another_connection_goes_to_the_previous_handler()
    {
        IntPtr other = 0x1002;

        Raise(other, BadMatch).Should().Be(PreviousAnswer);

        _forwarded.Should().Equal(other);
        X11ErrorGuard.TakeError(other).Should().Be(0);
    }
}
