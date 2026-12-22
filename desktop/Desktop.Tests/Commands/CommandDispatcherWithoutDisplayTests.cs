// Same FFmpeg constraint as CommandDispatcherTests: "webrtc.offer" is dispatched only because the
// ICE server fetch below fails, which ends it before FFmpeg is needed.

using System.Text.Json;
using Desktop.Commands;
using Desktop.Models;
using Desktop.Services;
using Desktop.Services.Display;
using Desktop.Services.Files;
using Desktop.Services.Files.FilesProtocol;
using Desktop.Tests.Commands.Fakes;
using Desktop.Tests.Services.Display;
using FluentAssertions;

namespace Desktop.Tests.Commands;

/// <summary>A machine without a usable display still answers everything that does not need one.</summary>
public sealed class CommandDispatcherWithoutDisplayTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "desktop-tests-" + Path.GetRandomFileName());
    private readonly LogService _log = TestLog.Create();
    private readonly AllowlistService _allowlist;
    private readonly FakePowerService _power = new();
    private readonly List<string> _sent = new();
    private readonly CommandDispatcher _dispatcher;

    public CommandDispatcherWithoutDisplayTests()
    {
        var shared = Path.Combine(_dir, "shared");
        Directory.CreateDirectory(shared);
        File.WriteAllText(Path.Combine(shared, "note.txt"), "hello");
        var allowlistPath = Path.Combine(_dir, "allowlist.json");
        File.WriteAllText(allowlistPath, JsonSerializer.Serialize(new { roots = new[] { shared } }));
        // Own log: its file watcher can log at any moment, and a test below counts lines.
        _allowlist = new AllowlistService(TestLog.Create(), allowlistPath);

        var display = new UnavailableDisplayBackend(DisplayUnavailableReason.NoDisplay);
        _dispatcher = new CommandDispatcher(
            new CommandJsonParser(), _log, s => { _sent.Add(s); return Task.CompletedTask; },
            new FakeTerminalService(), new ProcessService(_log), _power,
            display.Keyboard, display.Mouse, new InputStateTracker(_log), _allowlist, display.Screen,
            fetchIceServers: () => throw new InvalidOperationException("stop the offer here"), display: display);
    }

    public void Dispose()
    {
        _dispatcher.Dispose();
        (_allowlist as IDisposable)?.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private async Task<JsonElement> SendAsync(string command, string payload)
    {
        _sent.Clear();
        await _dispatcher.HandleRequestAsync(new CommandJsonParser().ParseRequest(
            $$"""{"id":"r-1","command":"{{command}}","payload":{{payload}}}"""));

        using var envelope = JsonDocument.Parse(_sent.Should().ContainSingle().Subject);
        using var data = JsonDocument.Parse(envelope.RootElement.GetProperty("data").GetString()!);
        return data.RootElement.Clone();
    }

    [Fact]
    public async Task Terminal_and_power_commands_are_answered()
    {
        var terminal = await SendAsync("terminal.whoAmI", "{}");
        var power = await SendAsync("power.lock", "{}");

        terminal.GetProperty("status").GetString().Should().Be("success");
        power.GetProperty("status").GetString().Should().Be("success");
        _power.Calls.Should().Equal("lock");
    }

    [Fact]
    public async Task File_requests_are_answered()
    {
        var ops = new FileOperationsService(new PathCanonicalizer(_allowlist), _allowlist, _log);
        var path = JsonSerializer.Serialize(Path.Combine(_dir, "shared"));
        var sent = new List<string>();

        await FilesCtlChannel.HandleAsync(
            raw: $$$"""{"id":"f-1","command":"files.list","payload":{"path":{{{path}}}}}""",
            handlers: FilesCommandHandlers.Build(ops),
            filesRead: () => true,
            filesWrite: () => true,
            send: s => sent.Add(s),
            log: _log);

        using var doc = JsonDocument.Parse(sent.Should().ContainSingle().Subject);
        doc.RootElement.GetProperty("status").GetString().Should().Be("success");
        sent[0].Should().Contain("note.txt");
    }

    [Theory]
    [InlineData("mouse.move", """{"x":1,"y":1}""")]
    [InlineData("mouse.click", """{"button":0,"delayMs":0}""")]
    [InlineData("keyboard.keyDown", """{"key":65}""")]
    [InlineData("keyboard.typeText", """{"text":"hi"}""")]
    public async Task Input_commands_return_an_error_naming_the_reason(string command, string payload)
    {
        var response = await SendAsync(command, payload);

        response.GetProperty("status").GetString().Should().Be("error");
        response.GetProperty("error").GetString().Should().Contain("no_display");
    }

    [Fact]
    public async Task An_offer_reports_the_display_status_to_the_browser()
    {
        await _dispatcher.HandleRequestAsync(new CommandJsonParser().ParseRequest(
            """{"command":"webrtc.offer","payload":{"sdp":"v=0"}}"""));

        using var envelope = JsonDocument.Parse(_sent.Should().ContainSingle().Subject);
        envelope.RootElement.GetProperty("command").GetString().Should().Be("message");
        envelope.RootElement.GetProperty("data").GetString().Should().Be(
            """{"command":"webrtc.display_status","payload":{"screen":{"state":"unavailable","reason":"no_display"},"input":{"state":"unavailable","reason":"no_display"}}}""");
    }

    [Fact]
    public async Task Refused_input_logs_one_line_without_a_stack_trace()
    {
        var before = _log.Snapshot().Count;

        await _dispatcher.HandleRequestAsync(new CommandJsonParser().ParseRequest(
            """{"command":"mouse.move","payload":{"x":1,"y":1}}"""));

        _sent.Should().BeEmpty("the request has no id");
        var line = _log.Snapshot().Skip(before).Should().ContainSingle().Subject;
        line.Should().Contain("outcome=unavailable").And.NotContain("Exception");
    }
}
