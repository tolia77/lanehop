using System.Text.Json;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Tests.Services.Display;
using FluentAssertions;

namespace Desktop.Tests.Services;

/// <summary>
/// WebRtcService tells the browser whether screen and input work, as <c>webrtc.display_status</c>.
/// The offers here are real ones; a failing ICE server fetch ends them before FFmpeg is needed.
/// </summary>
public sealed class WebRtcDisplayStatusTests : IDisposable
{
    private const string BothWork =
        """{"command":"webrtc.display_status","payload":{"screen":{"state":"available"},"input":{"state":"available"}}}""";
    private const string NoScreen =
        """{"command":"webrtc.display_status","payload":{"screen":{"state":"unavailable","reason":"no_display"},"input":{"state":"available"}}}""";

    private static readonly CapabilityStatus NoDisplay =
        CapabilityStatus.Unavailable(UnavailableReason.NoDisplay);

    private sealed class OfferEnded : Exception;

    private readonly ChangingDisplay _display = new();
    private readonly List<string> _events = new();
    private readonly WebRtcService _service;
    private Func<string, Task> _send;

    public WebRtcDisplayStatusTests()
    {
        _send = Record;
        _service = new WebRtcService(
            TestLog.Create(),
            message => _send(message),
            _display,
            fetchIceServers: () =>
            {
                Record("ice");
                throw new OfferEnded();
            });
    }

    public void Dispose() => _service.Dispose();

    private Task Record(string item)
    {
        lock (_events) _events.Add(item);
        return Task.CompletedTask;
    }

    private Task OfferAsync() =>
        _service.Invoking(s => s.HandleOfferAsync("v=0")).Should().ThrowAsync<OfferEnded>();

    [Fact]
    public async Task An_offer_reports_a_working_device_before_the_slow_part()
    {
        await OfferAsync();

        _events.Should().Equal(BothWork, "ice");
    }

    [Fact]
    public async Task Every_offer_reports_the_status_again()
    {
        await OfferAsync();
        await OfferAsync();

        _events.Should().Equal(BothWork, "ice", BothWork, "ice");
    }

    [Fact]
    public async Task Input_can_be_the_only_unavailable_part()
    {
        _display.Change(input: CapabilityStatus.Unavailable(UnavailableReason.Error));

        await OfferAsync();

        using var message = JsonDocument.Parse(_events[0]);
        var payload = message.RootElement.GetProperty("payload");
        payload.GetProperty("screen").GetProperty("state").GetString().Should().Be("available");
        payload.GetProperty("input").GetProperty("state").GetString().Should().Be("unavailable");
        payload.GetProperty("input").GetProperty("reason").GetString().Should().Be("error");
    }

    [Fact]
    public async Task A_failed_send_does_not_stop_the_offer()
    {
        _send = _ => throw new IOException("socket closed");

        await OfferAsync();

        _events.Should().Equal("ice");
    }

    [Fact]
    public async Task A_change_after_an_offer_is_reported()
    {
        await OfferAsync();
        _events.Clear();

        _display.Change(screen: NoDisplay);
        _display.Change(screen: CapabilityStatus.Available);

        _events.Should().Equal(NoScreen, BothWork);
    }

    [Fact]
    public void A_change_before_any_offer_is_not_reported()
    {
        _display.Change(screen: NoDisplay);

        _events.Should().BeEmpty();
    }

    [Fact]
    public async Task A_change_after_stop_is_not_reported_until_the_next_offer()
    {
        await OfferAsync();
        _service.Stop();
        _events.Clear();

        _display.Change(screen: NoDisplay);
        _events.Should().BeEmpty();

        await OfferAsync();
        _events.Should().Equal(NoScreen, "ice");
    }

    [Fact]
    public async Task Changes_during_a_slow_send_end_with_the_current_state()
    {
        await OfferAsync();
        _events.Clear();
        var release = new TaskCompletionSource();
        var settled = new TaskCompletionSource();
        _send = async message =>
        {
            await release.Task;
            await Record(message);
            if (_events.Count == 3) settled.SetResult();
        };

        _display.Change(screen: NoDisplay);
        _display.Change(input: NoDisplay);
        _display.Change(screen: CapabilityStatus.Available, input: CapabilityStatus.Available);
        release.SetResult();
        await settled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // The later messages wait for the first one, and only then read the status.
        _events.Should().Equal(NoScreen, BothWork, BothWork);
    }

    [Fact]
    public async Task Dispose_stops_listening_to_the_backend()
    {
        await OfferAsync();

        _service.Dispose();

        _display.Listeners.Should().Be(0);
    }
}
