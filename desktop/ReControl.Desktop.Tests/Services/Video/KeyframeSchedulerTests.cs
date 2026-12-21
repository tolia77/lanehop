using FluentAssertions;
using ReControl.Desktop.Services.Video;

namespace ReControl.Desktop.Tests.Services.Video;

public class KeyframeSchedulerTests
{
    private static KeyframeScheduler Started()
    {
        var s = new KeyframeScheduler();
        s.Restart();
        return s;
    }

    [Fact]
    public void Repeats_the_picture_at_each_startup_step_then_goes_quiet()
    {
        var s = Started();
        var fired = new List<long>();
        for (long t = 0; t <= 20_000; t += 40)
            if (s.TakeDue(t)) fired.Add(t);

        fired.Should().HaveCount(KeyframeScheduler.StartupStepsMs.Length);
        fired.Zip(KeyframeScheduler.StartupStepsMs, (at, step) => at - step).Should().OnlyContain(d => d >= 0 && d <= 40);
    }

    [Fact]
    public void A_request_is_due_once()
    {
        var s = Started();
        for (long t = 0; t <= 10_000; t += 40) s.TakeDue(t);

        s.Request();
        s.TakeDue(11_000).Should().BeTrue();
        s.TakeDue(12_000).Should().BeFalse();
    }

    [Fact]
    public void A_burst_of_requests_is_spaced_out_but_never_lost()
    {
        var s = Started();
        for (long t = 0; t <= 10_000; t += 40) s.TakeDue(t);

        s.Request();
        s.TakeDue(11_000).Should().BeTrue();
        s.Request();
        s.TakeDue(11_040).Should().BeFalse("too soon after the last one");
        s.TakeDue(11_000 + KeyframeScheduler.MinSpacingMs).Should().BeTrue("the request stays pending");
    }

    [Fact]
    public void Restart_repeats_the_startup_steps_on_a_new_clock()
    {
        var s = Started();
        for (long t = 0; t <= 100_000; t += 40) s.TakeDue(t);

        s.Restart();
        s.TakeDue(KeyframeScheduler.StartupStepsMs[0]).Should().BeTrue();
    }
}
