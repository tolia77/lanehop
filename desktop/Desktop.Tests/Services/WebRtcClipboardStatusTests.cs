using Desktop.Services;
using Desktop.Services.Clipboard;
using Desktop.Tests.Clipboard;
using Desktop.Tests.Services.Display;
using FluentAssertions;

namespace Desktop.Tests.Services;

/// <summary>
/// WebRtcService tells the browser whether the clipboard works, as <c>webrtc.clipboard_status</c>.
/// The sending rules shared with the display status are covered by <see cref="WebRtcDisplayStatusTests"/>.
/// </summary>
public sealed class WebRtcClipboardStatusTests : IDisposable
{
    private const string Works =
        """{"command":"webrtc.clipboard_status","payload":{"state":"available"}}""";
    private const string Wayland =
        """{"command":"webrtc.clipboard_status","payload":{"state":"unavailable","reason":"unsupported_session"}}""";
    private const string Failed =
        """{"command":"webrtc.clipboard_status","payload":{"state":"unavailable","reason":"error"}}""";

    private sealed class OfferEnded : Exception;

    private readonly string _settingsPath = Path.Combine(Path.GetTempPath(), $"clip-{Guid.NewGuid():N}.json");
    private readonly FakeClipboardWatcher _watcher = new();
    private readonly List<string> _events = new();
    private readonly WebRtcService _service;
    private Func<string, Task> _send;

    public WebRtcClipboardStatusTests()
    {
        _send = Record;
        var log = TestLog.Create();
        _service = new WebRtcService(
            log,
            // The display status goes out with every offer and has its own tests.
            message => message.Contains("webrtc.display_status") ? Task.CompletedTask : _send(message),
            new ChangingDisplay(),
            clipboardSync: new ClipboardSyncService(
                _watcher, new ClipboardLoopGate(new SystemClock()), new ClipboardSettingsStore(_settingsPath), log),
            fetchIceServers: () =>
            {
                Record("ice");
                throw new OfferEnded();
            });
    }

    public void Dispose()
    {
        _service.Dispose();
        File.Delete(_settingsPath);
    }

    private Task Record(string item)
    {
        lock (_events) _events.Add(item);
        return Task.CompletedTask;
    }

    private Task OfferAsync() =>
        _service.Invoking(s => s.HandleOfferAsync("v=0")).Should().ThrowAsync<OfferEnded>();

    [Fact]
    public async Task Every_offer_reports_a_working_clipboard_once_before_the_slow_part()
    {
        await OfferAsync();
        await OfferAsync();

        _events.Should().Equal(Works, "ice", Works, "ice");
    }

    [Fact]
    public async Task An_unsupported_session_is_reported_with_its_reason()
    {
        _watcher.Change(CapabilityStatus.Unavailable(UnavailableReason.UnsupportedSession));

        await OfferAsync();

        _events.Should().Equal(Wayland, "ice");
    }

    [Fact]
    public async Task An_offer_restarts_a_watch_that_is_off_before_reporting()
    {
        _watcher.Change(CapabilityStatus.Unavailable(UnavailableReason.Error));
        _watcher.StartOutcome = CapabilityStatus.Available;

        await OfferAsync();

        _watcher.StartCalls.Should().Be(1);
        _events.Should().Equal(Works, "ice");
    }

    [Fact]
    public async Task An_offer_leaves_a_working_watch_alone()
    {
        await OfferAsync();

        _watcher.StartCalls.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failed_restart_is_reported_and_the_offer_goes_on(bool throws)
    {
        _watcher.Change(CapabilityStatus.Unavailable(UnavailableReason.Error));
        if (throws) _watcher.StartFailure = new InvalidOperationException("broken");

        await OfferAsync();

        _watcher.StartCalls.Should().Be(1);
        _events.Should().Equal(Failed, "ice");
    }

    [Fact]
    public async Task A_failed_send_does_not_stop_the_offer()
    {
        _send = _ => throw new IOException("socket closed");

        await OfferAsync();

        _events.Should().Equal("ice");
    }

    [Fact]
    public async Task Changes_are_reported_only_while_connected()
    {
        var failure = CapabilityStatus.Unavailable(UnavailableReason.Error);
        _watcher.Change(failure);
        _watcher.Change(CapabilityStatus.Available);
        _events.Should().BeEmpty();

        await OfferAsync();
        _events.Clear();
        _watcher.Change(failure);
        _events.Should().Equal(Failed);

        _service.Stop();
        _watcher.Change(CapabilityStatus.Available);
        _events.Should().Equal(Failed);
    }

    [Fact]
    public async Task Dispose_stops_listening_to_the_watcher()
    {
        await OfferAsync();

        _service.Dispose();

        _watcher.StatusListeners.Should().Be(0);
    }
}
