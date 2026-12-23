using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Desktop.Commands;
using Desktop.Models;
using Desktop.Services;
using Desktop.Services.Files;
using Desktop.Tests.Commands.Fakes;
using Desktop.Tests.Services.Display;

namespace Desktop.Tests.Commands;

/// <summary>
/// The replies to terminal.killProcess and terminal.startProcess, with real processes.
/// </summary>
public class ProcessCommandTests
{
    // Runs until killed, on every OS the tests run on.
    private static readonly (string Path, string Arguments) LongRunning =
        OperatingSystem.IsWindows() ? ("ping", "-n 60 127.0.0.1") : ("sleep", "60");

    private static async Task<JsonElement> SendAsync(string command, object payload)
    {
        var log = new LogService();
        string? sent = null;
        using var dispatcher = new CommandDispatcher(
            jsonParser: new CommandJsonParser(),
            log: log,
            sender: s => { sent = s; return Task.CompletedTask; },
            terminal: new FakeTerminalService(),
            processService: new ProcessService(log),
            power: new FakePowerService(),
            keyboard: new FakeKeyboardService(),
            mouse: new FakeMouseService(),
            inputTracker: new InputStateTracker(log),
            // Never touch the real user allowlist.
            allowlist: new AllowlistService(log, jsonPathOverride: Path.GetTempFileName()),
            display: new ChangingDisplay());

        var request = JsonSerializer.Serialize(new { id = "p-1", command, payload });
        await dispatcher.HandleRequestAsync(new CommandJsonParser().ParseRequest(request));

        using var envelope = JsonDocument.Parse(sent!);
        using var reply = JsonDocument.Parse(envelope.RootElement.GetProperty("data").GetString()!);
        return reply.RootElement.Clone();
    }

    private static Process StartLongRunning() =>
        Process.Start(new ProcessStartInfo(LongRunning.Path, LongRunning.Arguments)
        {
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        })!;

    [Fact]
    public async Task Kill_ends_the_process_and_answers_success()
    {
        using var process = StartLongRunning();
        try
        {
            var reply = await SendAsync("terminal.killProcess", new { pid = process.Id });

            reply.GetRawText().Should().Be("""{"id":"p-1","status":"success","result":{"success":true}}""");
            process.WaitForExit(5000).Should().BeTrue();
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }

    [Fact]
    public async Task Failed_kill_answers_with_an_error()
    {
        // Above the highest PID of Linux and macOS, and not a multiple of 4 as on Windows.
        const int noSuchPid = int.MaxValue;

        var reply = await SendAsync("terminal.killProcess", new { pid = noSuchPid });

        reply.GetProperty("status").GetString().Should().Be("error");
        reply.GetProperty("error").GetString().Should()
            .StartWith($"Could not kill process {noSuchPid}: ").And.Contain("not running");
        reply.TryGetProperty("result", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Start_answers_with_the_pid_of_the_running_process()
    {
        var reply = await SendAsync("terminal.startProcess",
            new { path = LongRunning.Path, arguments = LongRunning.Arguments, redirectOutput = true });

        reply.GetProperty("status").GetString().Should().Be("success");
        var pid = reply.GetProperty("result").GetProperty("pid").GetInt32();
        reply.GetRawText().Should().Be($$$"""{"id":"p-1","status":"success","result":{"pid":{{{pid}}}}}""");
        using var process = Process.GetProcessById(pid);
        process.Kill();
    }

    [Fact]
    public async Task Failed_start_answers_with_a_short_error()
    {
        // redirectOutput: without it, Linux and macOS hand an unknown file to the desktop's opener.
        var reply = await SendAsync("terminal.startProcess",
            new { path = "no-such-program", redirectOutput = true });

        reply.GetProperty("status").GetString().Should().Be("error");
        reply.GetProperty("error").GetString().Should()
            .StartWith("Could not start no-such-program: ").And.NotContain("working directory");
        reply.TryGetProperty("result", out _).Should().BeFalse();
    }
}
