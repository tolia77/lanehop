using System.Collections.Concurrent;
using System.Diagnostics;
using Desktop.Platform.Linux;
using Desktop.Platform.Linux.Helper;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Video;
using Desktop.Tests.Services.Display;
using FluentAssertions;
using HelperProtocol;

namespace Desktop.Tests.Platform.Linux.Helper;

/// <summary>
/// What the app reports while the helper comes, goes and fails. The helper's server and the socket
/// are real; the graphics card is not.
/// </summary>
public sealed class HelperDisplayBackendTests : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    private readonly string _directory = Directory.CreateTempSubdirectory("desktop-tests-").FullName;
    private readonly string _socket;
    private readonly FakePictureSource _source = new();
    private readonly FakeDevices _devices = new();
    private readonly FakeDrawer _drawer = new();
    private readonly LogService _log = TestLog.Create();
    private volatile ReplyStatus _access = ReplyStatus.Ok;
    private RunningHelper? _helper;
    private IDisplayBackend? _backend;

    public HelperDisplayBackendTests() => _socket = Path.Combine(_directory, "helper.sock");

    public void Dispose()
    {
        _backend?.Dispose();
        _helper?.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    private void StartHelper() => _helper = new RunningHelper(_socket, _ => _access, _source, _devices);

    private void StopHelper()
    {
        _helper!.Dispose();
        _helper = null;
        _access = ReplyStatus.OtherProgram; // ends the open connections as well
        File.Delete(_socket);
    }

    /// <summary>Chosen the way the app does it, in a Wayland session.</summary>
    private IDisplayBackend Open() => _backend = DisplayBackendSelector.Select(
        [
            new X11DisplayBackendProvider(LinuxSessionKind.Wayland),
            new HelperDisplayBackendProvider(LinuxSessionKind.Wayland, _socket, _drawer.Start),
        ], _log);

    private string Status => $"{_backend!.ScreenStatus.WireReason ?? "available"}/{_backend.InputStatus.WireReason ?? "available"}";

    /// <summary>Screen and input change independently of each other, so each has its own row.</summary>
    private (ConcurrentQueue<string> Screen, ConcurrentQueue<string> Input) FollowReports()
    {
        var reports = (Screen: new ConcurrentQueue<string>(), Input: new ConcurrentQueue<string>());
        _backend!.StatusChanged += () =>
        {
            var parts = Status.Split('/');
            reports.Screen.Enqueue(parts[0]);
            reports.Input.Enqueue(parts[1]);
        };
        return reports;
    }

    private void ShouldHaveReported((ConcurrentQueue<string> Screen, ConcurrentQueue<string> Input) reports, params string[] expected)
    {
        // The event follows right after the status.
        bool Ended(ConcurrentQueue<string> r) => r.LastOrDefault() == expected[^1];
        SpinWait.SpinUntil(() => Ended(reports.Screen) && Ended(reports.Input), Deadline);
        foreach (var row in new[] { reports.Screen, reports.Input })
            row.Where((s, i) => i == 0 || row.ElementAt(i - 1) != s).SkipWhile(s => s != expected[0]).Should().Equal(expected);
    }

    private void ShouldBecome(string status)
    {
        SpinWait.SpinUntil(() => Status == status, Deadline);
        Status.Should().Be(status);
    }

    [LinuxFact]
    public void Without_the_helper_it_is_missing_and_found_once_installed()
    {
        var backend = Open();
        backend.Name.Should().Be("helper");
        Status.Should().Be("helper_missing/helper_missing");
        backend.Invoking(b => b.Keyboard.KeyDown(65)).Should().Throw<DisplayUnavailableException>()
            .Which.Reason.Should().Be(UnavailableReason.HelperMissing);
        var screen = backend.Screen;

        StartHelper();

        ShouldBecome("available/available");
        backend.Screen.Should().BeSameAs(screen).And.NotBeNull();
        backend.Screen!.Capture().Frame.Should().BeEquivalentTo(new { Width = 4, Height = 3 });
    }

    [LinuxFact]
    public void A_stopped_helper_is_noticed_without_a_viewer_and_found_again()
    {
        StartHelper();
        Open();
        ShouldBecome("available/available");
        var reports = FollowReports();

        StopHelper();
        ShouldBecome("helper_missing/helper_missing");

        _access = ReplyStatus.Ok;
        StartHelper();
        ShouldBecome("available/available");
        ShouldHaveReported(reports, "helper_missing", "available");
    }

    [LinuxFact]
    public void Nothing_is_available_before_the_first_picture()
    {
        _source.Status = ReplyStatus.NoPicture;
        StartHelper();
        Open();

        Thread.Sleep(3000);
        Status.Should().Be("no_picture/available");

        _source.Status = ReplyStatus.Ok;
        ShouldBecome("available/available");
    }

    [LinuxFact]
    public void A_blanked_monitor_is_reported_while_somebody_watches()
    {
        StartHelper();
        var backend = Open();
        ShouldBecome("available/available");

        _source.Status = ReplyStatus.NoPicture;
        var lost = Stopwatch.StartNew();
        while (backend.ScreenStatus.IsAvailable && lost.Elapsed < Deadline)
        {
            backend.Screen!.Capture().Outcome.Should().Be(ScreenCaptureOutcome.Lost);
            Thread.Sleep(30);
        }
        Status.Should().Be("no_picture/available");
        lost.ElapsedMilliseconds.Should().BeGreaterThan(1900);

        _source.Status = ReplyStatus.Ok;
        backend.Screen!.Capture().Outcome.Should().Be(ScreenCaptureOutcome.New);
        Status.Should().Be("available/available");
    }

    [LinuxFact]
    public void Another_active_user_means_no_picture_until_they_are_gone()
    {
        StartHelper();
        Open();
        ShouldBecome("available/available");

        _access = ReplyStatus.OtherUser;
        ShouldBecome("no_picture/no_picture");

        _access = ReplyStatus.Ok;
        ShouldBecome("available/available");
    }

    [LinuxFact]
    public void A_refused_app_reports_an_error()
    {
        _access = ReplyStatus.OtherProgram;
        StartHelper();
        Open();

        ShouldBecome("error/error");
        _log.Snapshot().Should().ContainSingle(l => l.Contains(HelperPaths.App));
    }

    /// <summary>Takes pictures at frame rate, like the capture loop, until the status is there.</summary>
    private void ShouldBecomeWithAViewer(string status)
    {
        var waited = Stopwatch.StartNew();
        while (Status != status && waited.Elapsed < Deadline)
        {
            _backend!.Screen!.Capture();
            Thread.Sleep(30);
        }
        Status.Should().Be(status);
    }

    [LinuxFact]
    public void A_refused_app_reports_an_error_to_a_viewer_and_a_missing_helper_after_that()
    {
        _access = ReplyStatus.OtherProgram;
        StartHelper();
        Open();
        var reports = FollowReports();

        ShouldBecomeWithAViewer("error/error");
        StopHelper();
        ShouldBecomeWithAViewer("helper_missing/helper_missing");

        ShouldHaveReported(reports, "error", "helper_missing");
    }

    [LinuxTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_app_refused_after_it_was_served_reports_an_error(bool viewer)
    {
        StartHelper();
        Open();
        ShouldBecome("available/available");

        _access = ReplyStatus.OtherProgram;

        if (viewer) ShouldBecomeWithAViewer("error/error");
        else ShouldBecome("error/error");
    }

    [LinuxFact]
    public void A_served_helper_that_stops_answering_is_missing_without_a_viewer()
    {
        using var answers = new ManualResetEventSlim(true);
        using var helper = new RunningHelper(
            _socket, _ => { answers.Wait(); return ReplyStatus.Ok; }, _source, _devices);
        Open();
        ShouldBecome("available/available");
        try
        {
            answers.Reset();
            ShouldBecome("helper_missing/helper_missing");
        }
        finally
        {
            answers.Set();
        }
        ShouldBecome("available/available");
        _backend!.Dispose();
    }

    [LinuxFact]
    public void A_picture_that_cannot_be_drawn_is_unsupported_graphics_and_logged_once()
    {
        _drawer.Fails = true;
        StartHelper();
        var backend = Open();

        ShouldBecome("gpu_unsupported/available");
        for (int i = 0; i < 100; i++) backend.Screen!.Capture();
        _log.Snapshot().Should().ContainSingle(l => l.Contains("no such format"));
        _drawer.Opened.Should().BeLessThan(10, "preparing the card is not repeated for every picture");

        _drawer.Fails = false;
        ShouldBecome("available/available");
    }

    [LinuxFact]
    public void A_picture_the_helper_cannot_take_is_unsupported_graphics()
    {
        _source.Status = ReplyStatus.Unreadable;
        StartHelper();
        Open();

        ShouldBecome("gpu_unsupported/available");
    }

    [LinuxFact]
    public void A_helper_that_does_not_answer_is_missing_and_blocks_nothing()
    {
        using var silent = HelperSocket.Listen(_socket);
        var backend = Open();

        var capture = Stopwatch.StartNew();
        for (int i = 0; i < 3; i++) backend.Screen!.Capture().Outcome.Should().Be(ScreenCaptureOutcome.Lost);
        capture.ElapsedMilliseconds.Should().BeLessThan(3500, "each may wait for the watcher first");
        ShouldBecome("helper_missing/helper_missing");

        var closing = Stopwatch.StartNew();
        backend.Dispose();
        closing.ElapsedMilliseconds.Should().BeLessThan(1500);
    }

    [LinuxFact]
    public void Descriptors_do_not_pile_up()
    {
        StartHelper();
        var backend = Open();
        ShouldBecome("available/available");
        static int Count() => Directory.GetFiles("/proc/self/fd").Length;

        int before = Count();
        for (int i = 0; i < 300; i++) backend.Screen!.Capture();

        Count().Should().BeLessThan(before + 100, "both sides run in this process, next to other tests");
    }

    [LinuxFact]
    public void Missing_graphics_libraries_or_card_are_unsupported_graphics()
    {
        StartHelper();
        using var backend = new HelperDisplayBackendProvider(
            LinuxSessionKind.Wayland, _socket, _ => new GpuLayerDrawer(9999)).Open(_log);

        SpinWait.SpinUntil(() => backend.ScreenStatus.Reason == UnavailableReason.GpuUnsupported, Deadline)
            .Should().BeTrue();
    }
}
