using Desktop.Services;
using Desktop.Services.Clipboard;
using Desktop.Services.Display;
using Desktop.Tests.Services.Display;
using FluentAssertions;

namespace Desktop.Tests.Clipboard;

/// <summary>How a system-specific watcher's outcome becomes a status.</summary>
public class ClipboardWatcherBaseTests
{
    private sealed class ScriptedWatcher(Action<ScriptedWatcher>? open = null) : ClipboardWatcherBase(TestLog.Create())
    {
        public Action<ScriptedWatcher>? Open { get; set; } = open;
        public int Opened { get; private set; }
        public int Closed { get; private set; }

        protected override void OpenWatch()
        {
            Opened++;
            Open?.Invoke(this);
        }

        protected override void CloseWatch() => Closed++;

        public void Lose() => ReportLost("test");
    }

    private static List<CapabilityStatus> Changes(IClipboardWatcher watcher)
    {
        var changes = new List<CapabilityStatus>();
        watcher.StatusChanged += () => changes.Add(watcher.Status);
        return changes;
    }

    [Fact]
    public void Is_available_only_after_it_started()
    {
        var watcher = new ScriptedWatcher();
        watcher.Status.IsAvailable.Should().BeFalse();
        var changes = Changes(watcher);

        watcher.Start();
        watcher.Start();

        changes.Should().Equal(CapabilityStatus.Available);
        watcher.Opened.Should().Be(1);
    }

    [Fact]
    public void A_display_that_cannot_be_opened_gives_no_display()
    {
        var watcher = new ScriptedWatcher(
            _ => throw new DisplayUnavailableException(UnavailableReason.NoDisplay, "closed"));

        watcher.Start();

        watcher.Status.WireReason.Should().Be("no_display");
        watcher.Closed.Should().Be(1);
    }

    [Fact]
    public void Any_other_failure_gives_error_and_a_later_start_may_succeed()
    {
        var watcher = new ScriptedWatcher(_ => throw new InvalidOperationException("no extension"));

        watcher.Start();
        watcher.Status.WireReason.Should().Be("error");

        watcher.Open = null;
        watcher.Start();
        watcher.Status.IsAvailable.Should().BeTrue();
    }

    [Fact]
    public void A_watch_that_ends_by_itself_gives_error()
    {
        var watcher = new ScriptedWatcher();
        watcher.Start();
        var changes = Changes(watcher);

        watcher.Lose();

        changes.Should().Equal(CapabilityStatus.Unavailable(UnavailableReason.Error));
    }

    [Fact]
    public void A_watch_that_ends_while_starting_never_becomes_available()
    {
        var watcher = new ScriptedWatcher(w => w.Lose());

        watcher.Start();

        watcher.Status.WireReason.Should().Be("error");
    }

    [Fact]
    public void A_lost_watch_is_closed_and_opened_again_by_the_next_start()
    {
        var watcher = new ScriptedWatcher();
        watcher.Start();
        watcher.Lose();
        watcher.Closed.Should().Be(0, "the watcher's own thread reports the loss and cannot wait for itself");
        var changes = Changes(watcher);
        var closedBeforeOpening = 0;
        watcher.Open = w => closedBeforeOpening = w.Closed;

        watcher.Start();
        watcher.Start();

        closedBeforeOpening.Should().Be(1);
        watcher.Opened.Should().Be(2);
        watcher.Closed.Should().Be(1);
        changes.Should().Equal(CapabilityStatus.Available);
    }

    [Fact]
    public void A_lost_watch_that_cannot_reopen_says_why_and_can_be_tried_again()
    {
        var watcher = new ScriptedWatcher();
        watcher.Start();
        watcher.Lose();

        watcher.Open = _ => throw new DisplayUnavailableException(UnavailableReason.NoDisplay, "closed");
        watcher.Start();
        watcher.Status.WireReason.Should().Be("no_display");

        watcher.Open = null;
        watcher.Start();
        watcher.Status.IsAvailable.Should().BeTrue();
    }

    /// <summary>Two starts can meet: a sign-in on the UI thread and a browser connecting.</summary>
    [Fact]
    public void A_start_during_another_start_does_nothing()
    {
        // Lost while still opening, so only the start in progress holds the second one back.
        var watcher = new ScriptedWatcher(w => { w.Lose(); if (w.Opened == 1) w.Start(); });

        watcher.Start();

        watcher.Opened.Should().Be(1);
        watcher.Closed.Should().Be(0);
    }

    [Fact]
    public void A_watcher_disposed_while_starting_closes_what_it_opened()
    {
        var closedDuringOpening = -1;
        var watcher = new ScriptedWatcher(w =>
        {
            w.Dispose();
            closedDuringOpening = w.Closed;
        });

        watcher.Start();

        closedDuringOpening.Should().Be(0);
        watcher.Closed.Should().Be(1);
        watcher.Status.IsAvailable.Should().BeFalse();
    }

    [Fact]
    public void Dispose_closes_once_and_prevents_a_new_start()
    {
        var watcher = new ScriptedWatcher();
        watcher.Start();

        watcher.Dispose();
        watcher.Dispose();
        watcher.Start();

        watcher.Closed.Should().Be(1);
        watcher.Opened.Should().Be(1);
        watcher.Status.IsAvailable.Should().BeFalse();
    }
}
