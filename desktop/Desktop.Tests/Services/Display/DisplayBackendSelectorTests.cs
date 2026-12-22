using Desktop.Services.Display;
using Desktop.Tests.Commands.Fakes;
using FluentAssertions;

namespace Desktop.Tests.Services.Display;

public class DisplayBackendSelectorTests
{
    private static readonly DisplayPartStatus NoDisplay = DisplayPartStatus.Unavailable(DisplayUnavailableReason.NoDisplay);
    private static readonly DisplayPartStatus Unsupported = DisplayPartStatus.Unavailable(DisplayUnavailableReason.UnsupportedSession);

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
        var chosen = new FakeProvider("b", DisplayPartStatus.Available);
        var later = new FakeProvider("c", DisplayPartStatus.Available);

        var backend = DisplayBackendSelector.Select([refused, chosen, later], TestLog.Create());

        backend.Name.Should().Be("b");
        refused.OpenCalls.Should().Be(0);
        later.OpenCalls.Should().Be(0);
    }

    [Fact]
    public void One_working_part_is_enough()
    {
        var inputOnly = new FakeProvider("a", DisplayPartStatus.Available, log => DisplayBackend.Open(
            "a", log, () => throw new InvalidOperationException("boom"), () => new FakeKeyboardService(), () => new FakeMouseService()));

        DisplayBackendSelector.Select([inputOnly], TestLog.Create()).Name.Should().Be("a");
    }

    [Fact]
    public void A_candidate_that_opens_with_nothing_working_is_skipped()
    {
        var broken = new FakeProvider("a", DisplayPartStatus.Available,
            _ => new UnavailableDisplayBackend(DisplayUnavailableReason.NoDisplay));
        var working = new FakeProvider("b", DisplayPartStatus.Available);

        DisplayBackendSelector.Select([broken, working], TestLog.Create()).Name.Should().Be("b");
    }

    [Fact]
    public void A_failed_open_explains_more_than_an_earlier_refusal()
    {
        var refused = new FakeProvider("a", Unsupported);
        var broken = new FakeProvider("b", DisplayPartStatus.Available,
            _ => new UnavailableDisplayBackend(DisplayUnavailableReason.NoDisplay));

        DisplayBackendSelector.Select([refused, broken], TestLog.Create()).ScreenStatus.Should().Be(NoDisplay);
    }

    [Fact]
    public void A_throwing_candidate_does_not_escape()
    {
        var throwing = new FakeProvider("a", DisplayPartStatus.Available, _ => throw new InvalidOperationException("boom"));

        DisplayBackendSelector.Select([throwing], TestLog.Create())
            .ScreenStatus.Should().Be(DisplayPartStatus.Unavailable(DisplayUnavailableReason.Error));
    }
}
