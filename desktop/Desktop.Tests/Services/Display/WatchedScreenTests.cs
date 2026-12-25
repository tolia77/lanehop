using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Video;
using Desktop.Tests.Services.Video;
using FluentAssertions;

namespace Desktop.Tests.Services.Display;

/// <summary>When a picture counts as lost, and when that is reported.</summary>
public sealed class WatchedScreenTests
{
    private const int StepMs = 50;

    private readonly ScriptedScreen _source = new();
    private readonly FakePower _power = new();
    private readonly List<string> _reports = [];
    private readonly WatchedScreen _screen;
    private long _now = 1_000_000;

    public WatchedScreenTests()
    {
        _screen = new WatchedScreen(_source, _power, TestLog.Create(), () => _now);
        _screen.StatusChanged += () => _reports.Add(_screen.Status.WireReason ?? "available");
    }

    private static ScreenFrame Black(int width = 65, int height = 3, int padding = 8) =>
        new(width, height, width * 4 + padding);

    /// <summary>Takes pictures for the given time and returns what they were.</summary>
    private List<ScreenCaptureOutcome> Watch(int ms)
    {
        var outcomes = new List<ScreenCaptureOutcome>();
        for (long end = _now + ms; _now < end; _now += StepMs)
            outcomes.Add(_screen.Capture().Outcome);
        return outcomes;
    }

    [Fact]
    public void A_failing_capture_is_reported_once_after_two_seconds()
    {
        Watch(2000);
        _reports.Should().BeEmpty();

        Watch(10_000);
        _reports.Should().Equal("no_picture");
    }

    [Fact]
    public void A_loss_is_reported_with_its_reason_and_so_is_a_lasting_change_of_it()
    {
        _source.Answer(() => ScreenCaptureResult.LostBecause(UnavailableReason.NoPicture));
        Watch(1000);
        _source.Answer(() => ScreenCaptureResult.LostBecause(UnavailableReason.GpuUnsupported));
        Watch(1100);
        _reports.Should().Equal("gpu_unsupported");

        _source.Answer(() => ScreenCaptureResult.LostBecause(UnavailableReason.HelperMissing));
        Watch(1900);
        _source.Answer(() => ScreenCaptureResult.LostBecause(UnavailableReason.GpuUnsupported));
        Watch(3000);
        _reports.Should().Equal("gpu_unsupported");

        _source.Answer(() => ScreenCaptureResult.LostBecause(UnavailableReason.HelperMissing));
        Watch(2100);
        _reports.Should().Equal("gpu_unsupported", "helper_missing");
    }

    [Fact]
    public void A_screen_that_was_never_seen_becomes_available_with_the_first_picture()
    {
        var screen = new WatchedScreen(
            _source, power: null, TestLog.Create(), () => _now, UnavailableReason.HelperMissing);
        int reports = 0;
        screen.StatusChanged += () => reports++;

        screen.Capture();
        screen.Status.WireReason.Should().Be("helper_missing");
        reports.Should().Be(0);

        _source.ShowOnce(4, 4, 10);
        screen.Capture().Outcome.Should().Be(ScreenCaptureOutcome.New);
        screen.Status.IsAvailable.Should().BeTrue();
        reports.Should().Be(1);
    }

    [Fact]
    public void A_throwing_capture_counts_as_lost()
    {
        _source.Answer(() => throw new InvalidOperationException("driver reset"));

        for (int i = 0; i <= 2000 / StepMs; i++, _now += StepMs)
            _screen.Invoking(s => s.Capture()).Should().Throw<InvalidOperationException>();

        _reports.Should().Equal("no_picture");
    }

    [Fact]
    public void Short_losses_are_not_reported_and_do_not_add_up()
    {
        for (int i = 0; i < 5; i++)
        {
            _source.Answer(() => ScreenCaptureResult.Lost);
            Watch(1900);
            _source.ShowOnce(4, 4, 10);
            Watch(StepMs);
        }

        _reports.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_sleeping_monitor_with_a_black_or_unchanged_picture_is_lost(bool black)
    {
        _power.IsAsleep = true;
        _source.Answer(() => black ? ScreenCaptureResult.New(Black()) : ScreenCaptureResult.Unchanged);

        Watch(2100).Should().OnlyContain(o => o == ScreenCaptureOutcome.Lost);

        _reports.Should().Equal("no_picture");
    }

    [Fact]
    public void A_sleeping_monitor_that_is_still_drawn_keeps_its_picture()
    {
        _power.IsAsleep = true;
        byte shade = 0;
        _source.Answer(() => ScreenCaptureResult.New(ScriptedScreen.Frame(4, 4, (byte)(shade++ % 200 + 1))));

        Watch(5000).Should().OnlyContain(o => o == ScreenCaptureOutcome.New);

        _reports.Should().BeEmpty();
        _power.Reads.Should().Be(0, "an ordinary picture needs no question about the monitor");
    }

    [Fact]
    public void The_same_picture_handed_out_as_new_is_unchanged()
    {
        // What X11 does: every capture is a new copy, also when the desktop stopped drawing.
        _source.Answer(() => ScreenCaptureResult.New(ScriptedScreen.Frame(4, 4, 10)));
        Watch(5000).Should().OnlyContain(o => o == ScreenCaptureOutcome.New);
        _reports.Should().BeEmpty("the monitor is on");

        _power.IsAsleep = true;
        Watch(2100).Should().OnlyContain(o => o == ScreenCaptureOutcome.Lost);
        _reports.Should().Equal("no_picture");

        _power.IsAsleep = false;
        _screen.Capture().Outcome.Should().Be(ScreenCaptureOutcome.New);
        _reports.Should().Equal("no_picture", "available");
    }

    [Fact]
    public void A_frozen_picture_is_noticed_when_buffers_are_reused()
    {
        // Like the capture loop: it gives back the frame before the current one.
        _power.IsAsleep = true;
        ScreenFrame? current = null, spare = null;
        var source = new RecyclingScreen();
        var screen = new WatchedScreen(source, _power, TestLog.Create(), () => _now);

        ScreenCaptureOutcome Next(byte shade)
        {
            source.Shade = shade;
            var result = screen.Capture(spare);
            if (result.Frame is { } frame) (spare, current) = (current, frame);
            return result.Outcome;
        }

        Next(10).Should().Be(ScreenCaptureOutcome.New);
        Next(20).Should().Be(ScreenCaptureOutcome.New);
        Next(20).Should().Be(ScreenCaptureOutcome.Lost);
        Next(20).Should().Be(ScreenCaptureOutcome.Lost);
        Next(10).Should().Be(ScreenCaptureOutcome.New);
        current!.Pixels.Should().OnlyContain(b => b == 10);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Watching_a_sleeping_monitor_needs_no_new_buffers(bool callerHasSpare)
    {
        _power.IsAsleep = true;
        var source = new RecyclingScreen();
        var screen = new WatchedScreen(source, _power, TestLog.Create(), () => _now);
        var spare = callerHasSpare ? new ScreenFrame(4, 4, 16) : null;

        // Black, as most sleeping monitors are.
        for (int i = 0; i < 100; i++, _now += StepMs)
            screen.Capture(spare).Outcome.Should().Be(ScreenCaptureOutcome.Lost);

        source.Buffers.Should().HaveCount(2);
    }

    private sealed class RecyclingScreen : Desktop.Services.Interfaces.IScreenCaptureService
    {
        public byte Shade { get; set; }
        public HashSet<ScreenFrame> Buffers { get; } = [];

        public ScreenCaptureResult Capture(ScreenFrame? recycled)
        {
            var frame = ScreenFrame.Reuse(recycled, 4, 4, 16);
            Array.Fill(frame.Pixels, Shade);
            Buffers.Add(frame);
            return ScreenCaptureResult.New(frame);
        }

        public void Dispose() { }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Black_or_still_with_the_monitor_on_is_a_normal_picture(bool black)
    {
        _source.Answer(() => black ? ScreenCaptureResult.New(Black()) : ScreenCaptureResult.Unchanged);

        Watch(5000).Should().NotContain(ScreenCaptureOutcome.Lost);

        _reports.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0, 0)] // first pixel
    [InlineData(64, 2)] // last pixel, after the last whole block
    public void One_pixel_of_any_color_makes_a_picture_not_black(int x, int y)
    {
        _power.IsAsleep = true;
        for (int color = 0; color < 3; color++)
        {
            var frame = Black();
            frame.Pixels[y * frame.Stride + x * 4 + color] = 1;
            _source.Answer(() => ScreenCaptureResult.New(frame));
            _screen.Capture().Frame.Should().BeSameAs(frame);
        }
    }

    [Fact]
    public void Unused_bytes_do_not_make_a_picture_bright()
    {
        _power.IsAsleep = true;
        var frame = Black();
        for (int y = 0; y < frame.Height; y++)
        {
            for (int x = 0; x < frame.Width; x++) frame.Pixels[y * frame.Stride + x * 4 + 3] = 255;
            Array.Fill<byte>(frame.Pixels, 255, y * frame.Stride + frame.Width * 4, frame.Stride - frame.Width * 4);
        }
        _source.Answer(() => ScreenCaptureResult.New(frame));

        _screen.Capture().Outcome.Should().Be(ScreenCaptureOutcome.Lost);
    }

    [Fact]
    public void The_first_real_picture_is_reported_at_once()
    {
        Watch(3000);
        _source.ShowOnce(4, 4, 10);

        _screen.Capture().Outcome.Should().Be(ScreenCaptureOutcome.New);

        _reports.Should().Equal("no_picture", "available");
    }

    [Fact]
    public void Waking_with_an_unchanged_picture_is_a_return_too()
    {
        _source.ShowOnce(4, 4, 10);
        Watch(StepMs);
        _power.IsAsleep = true;
        Watch(3000);
        _power.IsAsleep = false;

        _screen.Capture().Outcome.Should().Be(ScreenCaptureOutcome.Unchanged);

        _reports.Should().Equal("no_picture", "available");
    }

    [Fact]
    public void A_black_picture_held_back_during_sleep_is_given_out_on_waking()
    {
        _source.ShowOnce(4, 4, 10);
        Watch(StepMs);
        _power.IsAsleep = true;
        bool shown = false;
        _source.Answer(() =>
        {
            if (shown) return ScreenCaptureResult.Unchanged;
            shown = true;
            return ScreenCaptureResult.New(Black(6, 5));
        });
        Watch(3000);
        _power.IsAsleep = false;

        var frame = _screen.Capture().Frame;

        frame.Should().NotBeNull("the caller still has the picture from before");
        (frame!.Width, frame.Height).Should().Be((6, 5));
        frame.Pixels.Should().OnlyContain(b => b == 0);
        _screen.Capture().Outcome.Should().Be(ScreenCaptureOutcome.Unchanged);
    }

    /// <summary>A desktop that redraws at the given interval, each time differently, and is still in between.</summary>
    private void RedrawEvery(int ms, bool copies)
    {
        long start = _now;
        long drawn = -1;
        _source.Answer(() =>
        {
            long redraw = (_now - start) / ms;
            if (!copies && redraw == drawn) return ScreenCaptureResult.Unchanged;
            drawn = redraw;
            return ScreenCaptureResult.New(ScriptedScreen.Frame(4, 4, (byte)(redraw % 200 + 20)));
        });
    }

    /// <summary>Reports the loss of a picture that stands still on a sleeping monitor.</summary>
    private void LoseToSleep()
    {
        _source.Answer(() => ScreenCaptureResult.New(ScriptedScreen.Frame(4, 4, 10)));
        Watch(StepMs);
        _power.IsAsleep = true;
        Watch(3000);
        _reports.Should().Equal("no_picture");
    }

    [Theory]
    [InlineData(true)] // X11: every capture is a new copy
    [InlineData(false)] // Windows: only a redraw is new
    public void Single_redraws_do_not_end_a_loss_while_the_monitor_sleeps(bool copies)
    {
        LoseToSleep();
        RedrawEvery(5000, copies);

        Watch(30_000).Should().OnlyContain(o => o == ScreenCaptureOutcome.Lost);

        _reports.Should().Equal("no_picture");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_desktop_that_keeps_drawing_returns_while_the_monitor_sleeps(bool copies)
    {
        LoseToSleep();
        RedrawEvery(1000, copies);

        Watch(1900).Should().OnlyContain(o => o == ScreenCaptureOutcome.Lost);
        Watch(10_000);

        _reports.Should().Equal("no_picture", "available");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_redraw_held_back_during_sleep_is_given_out_on_waking(bool copies)
    {
        LoseToSleep();
        bool drawn = false;
        _source.Answer(() =>
        {
            if (drawn && !copies) return ScreenCaptureResult.Unchanged;
            drawn = true;
            return ScreenCaptureResult.New(ScriptedScreen.Frame(6, 5, 30));
        });
        Watch(3000);
        _power.IsAsleep = false;

        var frame = _screen.Capture().Frame;

        frame.Should().NotBeNull("the caller still has the picture from before");
        (frame!.Width, frame.Height, frame.Pixels[0]).Should().Be((6, 5, (byte)30));
        _reports.Should().Equal("no_picture", "available");
    }

    [Fact]
    public void The_time_starts_again_after_a_pause()
    {
        Watch(1900);
        _now += 1100;

        Watch(1900);
        _reports.Should().BeEmpty();

        Watch(200);
        _reports.Should().Equal("no_picture");
    }

    [Fact]
    public void A_reported_loss_outlasts_a_pause_until_a_picture_comes()
    {
        Watch(3000);
        _now += 60_000;

        Watch(1000);
        _reports.Should().Equal("no_picture");
        _screen.Status.WireReason.Should().Be("no_picture");
    }
}
