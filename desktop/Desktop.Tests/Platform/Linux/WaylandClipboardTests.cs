using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using Desktop.Native;
using Desktop.Services;
using Desktop.Services.Clipboard.Platforms;
using Desktop.Tests.Platform.Linux.Helper;
using FluentAssertions;

namespace Desktop.Tests.Platform.Linux;

/// <summary>The clipboard against a made-up desktop. Passing descriptors needs Linux.</summary>
[SupportedOSPlatform("linux")]
public sealed class WaylandClipboardTests : IDisposable
{
    private const string Cyrillic = "Привіт";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static readonly string LargeText = new('Ї', 1_000_000);

    private readonly string _directory = Directory.CreateTempSubdirectory("desktop-tests-").FullName;
    private readonly string _socket;
    private readonly FakeClipboardDesktop _desktop;
    private readonly WaylandClipboard _clipboard;
    private readonly BlockingCollection<string> _changes = [];

    public WaylandClipboardTests()
    {
        _socket = Path.Combine(_directory, "wayland-0");
        _desktop = new FakeClipboardDesktop(_socket);
        _clipboard = Create(_socket);
        _clipboard.ClipboardChanged += _changes.Add;
    }

    private WaylandClipboard Create(string? socket) =>
        new(new LogService(minLevel: "DEBUG", logDirectory: _directory), socket);

    public void Dispose()
    {
        _clipboard.Dispose();
        _desktop.Dispose();
        Directory.Delete(_directory, recursive: true);
        _desktop.Problems.Should().BeEmpty();
    }

    private void Start()
    {
        _clipboard.Start();
        _clipboard.Status.IsAvailable.Should().BeTrue();
    }

    private string NextChange() => _changes.TryTake(out var text, Limit) ? text : throw new TimeoutException("no change");

    private Task<string?> Read() => _clipboard.ReadTextAsync().WaitAsync(Limit);

    private Task Write(string text) => _clipboard.WriteTextAsync(text).WaitAsync(Limit);

    private Task<string> Paste(string type = "text/plain;charset=utf-8") => Task.Run(() => _desktop.Paste(type)).WaitAsync(Limit);

    private static async Task Eventually(Func<bool> condition)
    {
        for (var end = DateTime.UtcNow + Limit; !condition(); await Task.Delay(10))
            if (DateTime.UtcNow > end) throw new TimeoutException("it did not happen");
    }

    private void ExpectNoOtherChange()
    {
        // Changes come in order, so nothing was announced before this one.
        _desktop.Copy("last");
        NextChange().Should().Be("last");
        _changes.Should().BeEmpty();
    }

    // Opening

    [Fact]
    public void Without_the_interface_the_session_is_unsupported()
    {
        _desktop.Interface = null;

        _clipboard.Start();

        _clipboard.Status.WireReason.Should().Be("unsupported_session");
    }

    [Fact]
    public void Without_a_desktop_there_is_no_display()
    {
        using var noPath = Create(null);
        using var nothingThere = Create(Path.Combine(_directory, "missing"));
        var abandoned = Path.Combine(_directory, "abandoned");
        // Bound but not listening, so connections are refused. Disposing it would delete the file.
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(abandoned));
        using var nobodyListens = Create(abandoned);

        foreach (var clipboard in new[] { noPath, nothingThere, nobodyListens })
        {
            clipboard.Start();
            clipboard.Status.WireReason.Should().Be("no_display");
        }
    }

    [LinuxFact]
    public async Task A_silent_desktop_is_an_error_and_can_be_tried_again()
    {
        _desktop.Silent = true;
        _clipboard.Start();
        _clipboard.Status.WireReason.Should().Be("error");

        _desktop.Silent = false;
        Start();
        await Write("again");
        (await Paste()).Should().Be("again");
    }

    [LinuxTheory]
    [InlineData("ext_data_control_manager_v1", false)]
    [InlineData("zwlr_data_control_manager_v1", false)]
    [InlineData("ext_data_control_manager_v1", true)]
    public async Task Text_goes_both_ways(string interfaceName, bool split)
    {
        _desktop.Interface = interfaceName;
        _desktop.Split = split;
        Start();

        _desktop.Copy(Cyrillic);
        NextChange().Should().Be(Cyrillic);
        (await Read()).Should().Be(Cyrillic);

        await Write("Їжак\nпід дощем");
        (await Paste()).Should().Be("Їжак\nпід дощем");
        ExpectNoOtherChange();
    }

    // Reading

    [LinuxFact]
    public async Task Text_from_before_the_start_can_be_read_and_is_no_change()
    {
        _desktop.Copy("before");
        Start();

        (await Read()).Should().Be("before");
        ExpectNoOtherChange();
    }

    [LinuxFact]
    public async Task The_best_type_is_read()
    {
        Start();

        _desktop.Copy("a", "text/html", "text/plain", "UTF8_STRING", "text/plain;charset=utf-8");
        NextChange();
        _desktop.Copy("b", "text/plain", "UTF8_STRING");
        NextChange();
        _desktop.Copy("c", "text/plain");
        NextChange();

        _desktop.AskedTypes.Should().Equal("text/plain;charset=utf-8", "UTF8_STRING", "text/plain");
        await Eventually(() => _desktop.LiveOffers == 1);
    }

    [LinuxFact]
    public async Task The_middle_click_selection_is_ignored()
    {
        Start();
        _desktop.Copy("copied");
        NextChange();

        _desktop.SelectWithMiddleClick();

        (await Read()).Should().Be("copied");
        await Eventually(() => _desktop.LiveOffers == 1);
        ExpectNoOtherChange();
    }

    [LinuxFact]
    public async Task Large_text_is_complete_both_ways()
    {
        Start();

        _desktop.Copy(LargeText);
        (NextChange() == LargeText).Should().BeTrue();

        await Write(LargeText + "!");
        (await Paste() == LargeText + "!").Should().BeTrue();
    }

    [LinuxFact]
    public async Task Too_large_text_is_skipped()
    {
        Start();
        _desktop.Copy(new string('x', 4_000_001));

        (await Read()).Should().BeNull();
        Log().Should().Contain("more than 4000000 bytes");
        ExpectNoOtherChange();
    }

    [LinuxFact]
    public async Task A_newer_copy_replaces_one_that_is_still_read()
    {
        Start();
        int slow = -1;
        _desktop.Copy(["text/plain"], (_, pipe) => slow = pipe); // sends nothing
        await Eventually(() => slow >= 0);
        var waiting = Read();

        _desktop.Copy("newer");

        (await waiting).Should().Be("newer");
        NextChange().Should().Be("newer");
        ExpectNoOtherChange();
        DescriptorInterop.Close(slow);
    }

    [LinuxFact]
    public async Task What_is_not_text_reads_as_nothing()
    {
        Start();
        _desktop.Copy("image", "image/png");
        (await Read()).Should().BeNull();

        _desktop.Copy("text");
        NextChange().Should().Be("text");
        _desktop.Empty();
        await Eventually(() => _desktop.LiveOffers == 0);
        (await Read()).Should().BeNull();
        ExpectNoOtherChange();
    }

    [LinuxFact]
    public async Task An_owner_that_sends_nothing_fails_only_that_read()
    {
        Start();
        int stuck = -1;
        _desktop.Copy(["text/plain"], (_, pipe) =>
        {
            DescriptorInterop.Write(pipe, Encoding.UTF8.GetBytes(Cyrillic));
            stuck = pipe;
        });
        await Eventually(() => stuck >= 0);

        await FluentActions.Awaiting(Read).Should().ThrowAsync<TimeoutException>().WithMessage("The clipboard owner*");

        _clipboard.Status.IsAvailable.Should().BeTrue();
        Log().Should().Contain("did not send it in time").And.NotContain(Cyrillic);
        ExpectNoOtherChange();
        DescriptorInterop.Close(stuck);
    }

    // Writing

    [LinuxFact]
    public async Task A_written_text_can_be_pasted_until_somebody_else_copies()
    {
        Start();
        await Write("ours");

        foreach (var type in new[] { "text/plain;charset=utf-8", "UTF8_STRING", "text/plain", "UTF8_STRING" })
            (await Paste(type)).Should().Be("ours");
        (await Paste("image/png")).Should().BeEmpty();
        (await Read()).Should().Be("ours");
        _desktop.AskedTypes.Should().BeEmpty("our own text is not asked for");
        _desktop.ClientTypes.Should().HaveCount(4);

        _desktop.Copy("theirs");
        NextChange().Should().Be("theirs");
        (await Read()).Should().Be("theirs");
        await Eventually(() => _desktop.LiveSources == 0);
    }

    [LinuxFact]
    public async Task Repeated_writes_leave_nothing_behind()
    {
        Start();
        for (int i = 0; i < 20; i++)
        {
            await Write($"ours {i}");
            (await Paste()).Should().Be($"ours {i}");
        }

        await Eventually(() => _desktop.LiveSources == 1 && _desktop.LiveOffers == 0);
        ExpectNoOtherChange();
    }

    [LinuxFact]
    public async Task An_older_text_of_ours_that_another_program_offers_again_is_an_ordinary_copy()
    {
        Start();
        await Write("older");
        var types = _desktop.ClientTypes!;
        _desktop.Copy("theirs");
        NextChange().Should().Be("theirs");

        _desktop.Copy("older", types);
        NextChange().Should().Be("older");
        (await Read()).Should().Be("older");

        await Write("newer");
        _desktop.Copy("older", types);
        NextChange().Should().Be("older");
        (await Read()).Should().Be("older");
        ExpectNoOtherChange();
    }

    [LinuxFact]
    public async Task A_copy_just_before_our_write_does_not_come_back()
    {
        Start();
        _desktop.BeforeSelection = () => _desktop.Copy("overwritten");

        await Write("ours");

        (await Read()).Should().Be("ours");
        (await Paste()).Should().Be("ours");
        _desktop.BeforeSelection = null;
        ExpectNoOtherChange();
    }

    [LinuxFact]
    public async Task Programs_that_stop_or_quit_while_pasting_hold_nobody_up()
    {
        Start();
        await Write(LargeText);
        int stuck = _desktop.StartPaste("text/plain");
        DescriptorInterop.Close(_desktop.StartPaste("text/plain"));

        (await Paste() == LargeText).Should().BeTrue();
        _desktop.Copy("next");
        NextChange().Should().Be("next");

        // The one that was slow still gets everything.
        (await Task.Run(() => FakeClipboardDesktop.ReadAll(stuck)).WaitAsync(Limit) == LargeText).Should().BeTrue();
        DescriptorInterop.Close(stuck);
    }

    // The end

    [LinuxTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task When_the_connection_ends_what_waits_fails_and_a_new_start_works(bool politely)
    {
        Start();
        await Write(LargeText);
        int pasting = _desktop.StartPaste("text/plain");
        int asked = -1;
        _desktop.Copy(["text/plain"], (_, pipe) => asked = pipe);
        await Eventually(() => asked >= 0);
        var waiting = Read();

        if (politely) _desktop.EndAccess();
        else _desktop.HangUp();

        await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<InvalidOperationException>();
        await Eventually(() => !_clipboard.Status.IsAvailable);
        _clipboard.Status.WireReason.Should().Be("error");
        await FluentActions.Awaiting(() => Write("x")).Should().ThrowAsync<InvalidOperationException>();
        // Ends only when every copy of the other end is closed.
        (await Task.Run(() => FakeClipboardDesktop.ReadAll(pasting)).WaitAsync(Limit)).Length.Should().BeLessThan(LargeText.Length);
        DescriptorInterop.Close(pasting);
        DescriptorInterop.Close(asked);

        Start();
        await Write("again");
        (await Paste()).Should().Be("again");
    }

    [LinuxFact]
    public async Task A_desktop_that_falls_silent_fails_the_write_and_the_read_behind_it()
    {
        Start();
        _desktop.Silent = true;

        var write = Write(Cyrillic);
        var read = Read();

        await FluentActions.Awaiting(() => write).Should().ThrowAsync<TimeoutException>().WithMessage("The desktop*");
        await FluentActions.Awaiting(() => read).Should().ThrowAsync<TimeoutException>().WithMessage("The desktop*");

        await Eventually(() => !_clipboard.Status.IsAvailable);
        _clipboard.Status.WireReason.Should().Be("error");
        Log().Should().NotContain(Cyrillic);
    }

    [LinuxFact]
    public async Task Stopping_does_not_wait_for_a_silent_desktop()
    {
        Start();
        _desktop.Silent = true;
        var write = Write("x");

        await Task.Run(_clipboard.Stop).WaitAsync(TimeSpan.FromSeconds(1.5));

        await FluentActions.Awaiting(() => write).Should().ThrowAsync<Exception>();
        _desktop.Silent = false;
        Start();
    }

    [LinuxFact]
    public async Task The_log_has_no_text()
    {
        Start();
        _desktop.Copy(Cyrillic + " from there");
        NextChange();
        await Write(Cyrillic + " from here");
        await Paste();
        _clipboard.Stop();

        Log().Should().Contain("WaylandClipboard started").And.NotContain(Cyrillic).And.NotContain("from there").And.NotContain("from here");
    }

    private string Log()
    {
        using var file = new FileStream(
            Path.Combine(_directory, "app.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return new StreamReader(file).ReadToEnd();
    }
}
