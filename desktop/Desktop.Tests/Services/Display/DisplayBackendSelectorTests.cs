using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Interfaces;
using Desktop.Tests.Commands.Fakes;
using FluentAssertions;

namespace Desktop.Tests.Services.Display;

public class DisplayBackendSelectorTests
{
    private static readonly CapabilityStatus NoDisplay = CapabilityStatus.Unavailable(UnavailableReason.NoDisplay);
    private static readonly CapabilityStatus Unsupported = CapabilityStatus.Unavailable(UnavailableReason.UnsupportedSession);

    [Fact]
    public void No_candidates_gives_unsupported_session_and_logs_it()
    {
        var log = TestLog.Create();

        var backend = DisplayBackendSelector.Select([], log);

        backend.Should().BeOfType<UnavailableDisplayBackend>();
        backend.ScreenStatus.Should().Be(Unsupported);
        backend.InputStatus.Should().Be(Unsupported);
        log.Snapshot().Should().ContainSingle(l => l.Contains("unavailable") && l.Contains("unsupported_session"));
    }

    [Fact]
    public void Takes_the_first_candidate_that_opens_and_leaves_the_rest_closed()
    {
        var refused = new FakeProvider("a", Unsupported);
        var chosen = new FakeProvider("b", CapabilityStatus.Available);
        var later = new FakeProvider("c", CapabilityStatus.Available);

        var backend = DisplayBackendSelector.Select([refused, chosen, later], TestLog.Create());

        backend.Name.Should().Be("b");
        refused.OpenCalls.Should().Be(0);
        later.OpenCalls.Should().Be(0);
    }

    [Fact]
    public void One_working_part_is_enough()
    {
        var inputOnly = new FakeProvider("a", CapabilityStatus.Available, log => DisplayBackend.Open(
            "a", log, () => throw new InvalidOperationException("boom"), () => new FakeKeyboardService(), () => new FakeMouseService()));

        DisplayBackendSelector.Select([inputOnly], TestLog.Create()).Name.Should().Be("a");
    }

    [Fact]
    public void A_candidate_that_opens_with_nothing_working_is_skipped()
    {
        var broken = new FakeProvider("a", CapabilityStatus.Available,
            _ => new UnavailableDisplayBackend(UnavailableReason.NoDisplay));
        var working = new FakeProvider("b", CapabilityStatus.Available);

        DisplayBackendSelector.Select([broken, working], TestLog.Create()).Name.Should().Be("b");
    }

    [Fact]
    public void A_failed_open_explains_more_than_an_earlier_refusal()
    {
        var refused = new FakeProvider("a", Unsupported);
        var broken = new FakeProvider("b", CapabilityStatus.Available,
            _ => new UnavailableDisplayBackend(UnavailableReason.NoDisplay));

        DisplayBackendSelector.Select([refused, broken], TestLog.Create()).ScreenStatus.Should().Be(NoDisplay);
    }

    [Fact]
    public void Screen_and_input_keep_their_own_reasons()
    {
        var broken = new FakeProvider("a", CapabilityStatus.Available,
            _ => new UnavailableDisplayBackend(UnavailableReason.NoDisplay, UnavailableReason.Error));

        var backend = DisplayBackendSelector.Select([broken], TestLog.Create());

        backend.ScreenStatus.Should().Be(NoDisplay);
        backend.InputStatus.WireReason.Should().Be("error");
        backend.Invoking(b => b.Mouse.Click()).Should().Throw<DisplayUnavailableException>()
            .Which.Reason.Should().Be(UnavailableReason.Error);
    }

    [Fact]
    public void A_backend_that_may_recover_is_kept()
    {
        var recovering = new FakeProvider("a", CapabilityStatus.Available, _ => new RecoveringDisplay());
        var later = new FakeProvider("b", CapabilityStatus.Available);

        DisplayBackendSelector.Select([recovering, later], TestLog.Create()).Should().BeOfType<RecoveringDisplay>();
        later.OpenCalls.Should().Be(0);
    }

    private sealed class RecoveringDisplay : IDisplayBackend
    {
        private readonly UnavailableDisplayBackend _parts = new(UnavailableReason.HelperMissing);
        public string Name => "recovering";
        public bool MayRecover => true;
        public CapabilityStatus ScreenStatus => _parts.ScreenStatus;
        public CapabilityStatus InputStatus => _parts.InputStatus;
        public event Action? StatusChanged { add { } remove { } }
        public IScreenCaptureService? Screen => null;
        public IKeyboardService Keyboard => _parts.Keyboard;
        public IMouseService Mouse => _parts.Mouse;
        public void Dispose() { }
    }

    [Fact]
    public void A_throwing_candidate_does_not_escape()
    {
        var throwing = new FakeProvider("a", CapabilityStatus.Available, _ => throw new InvalidOperationException("boom"));

        DisplayBackendSelector.Select([throwing], TestLog.Create())
            .ScreenStatus.Should().Be(CapabilityStatus.Unavailable(UnavailableReason.Error));
    }
}
