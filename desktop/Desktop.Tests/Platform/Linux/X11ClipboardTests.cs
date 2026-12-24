using System.Runtime.Versioning;
using System.Text;
using Desktop.Services.Clipboard;
using Desktop.Services.Clipboard.Platforms;
using Desktop.Tests.Services.Display;
using FluentAssertions;

namespace Desktop.Tests.Platform.Linux;

/// <summary>
/// Needs an X server, so it runs only on Linux with DISPLAY set, for example under
/// <c>xvfb-run -s -noreset</c>. Without -noreset that server restarts between the tests.
/// </summary>
public sealed class X11FactAttribute : FactAttribute
{
    public X11FactAttribute()
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
            Skip = "Needs an X server";
    }
}

/// <summary>
/// Two clipboards with their own X11 connections, so each is another program to the other: one
/// serves its text and the other reads it.
/// </summary>
[SupportedOSPlatform("linux")]
[CollectionDefinition(nameof(X11ClipboardTests), DisableParallelization = true)]
[Collection(nameof(X11ClipboardTests))]
public sealed class X11ClipboardTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private readonly X11Clipboard _ours = new(TestLog.Create());
    private readonly X11Clipboard _other = new(TestLog.Create());

    public void Dispose()
    {
        _ours.Dispose();
        _other.Dispose();
    }

    private void Start()
    {
        _ours.Start();
        _other.Start();
        _ours.Status.IsAvailable.Should().BeTrue();
        _other.Status.IsAvailable.Should().BeTrue();
    }

    private static Task<string> NextChange(ISystemClipboard clipboard)
    {
        var change = new TaskCompletionSource<string>();
        clipboard.ClipboardChanged += text => change.TrySetResult(text);
        return change.Task.WaitAsync(Limit);
    }

    public static string LargeText { get; } = new StringBuilder().Insert(0, "Привіт, світе! ", 74_000).ToString();

    [X11Fact]
    public async Task A_written_text_reaches_the_other_program_and_is_no_change_of_our_own()
    {
        Start();
        var echoes = 0;
        _ours.ClipboardChanged += _ => echoes++;
        var change = NextChange(_other);

        await _ours.WriteTextAsync("Привіт\nсвіте").WaitAsync(Limit);

        (await change).Should().Be("Привіт\nсвіте");
        (await _other.ReadTextAsync().WaitAsync(Limit)).Should().Be("Привіт\nсвіте");
        (await _ours.ReadTextAsync().WaitAsync(Limit)).Should().Be("Привіт\nсвіте");
        echoes.Should().Be(0);
    }

    [X11Fact]
    public async Task A_text_near_the_limit_travels_in_parts()
    {
        Encoding.UTF8.GetByteCount(LargeText).Should().BeInRange(1_800_000, 2_000_000);
        Start();
        var change = NextChange(_other);

        await _ours.WriteTextAsync(LargeText).WaitAsync(Limit);

        (await change == LargeText).Should().BeTrue();
        (await _other.ReadTextAsync().WaitAsync(Limit) == LargeText).Should().BeTrue();
    }

    [X11Fact]
    public async Task The_clipboard_changes_hands_back_and_forth()
    {
        Start();

        for (var i = 0; i < 20; i++)
        {
            await _ours.WriteTextAsync($"ours {i}").WaitAsync(Limit);
            (await _other.ReadTextAsync().WaitAsync(Limit)).Should().Be($"ours {i}");
            await _other.WriteTextAsync($"other {i}").WaitAsync(Limit);
            (await _ours.ReadTextAsync().WaitAsync(Limit)).Should().Be($"other {i}");
        }
    }

    [X11Fact]
    public async Task A_newer_text_replaces_one_that_is_still_travelling()
    {
        Start();
        var seen = new List<string>();
        var last = new TaskCompletionSource();
        _other.ClipboardChanged += text =>
        {
            seen.Add(text);
            if (text == "newer") last.SetResult();
        };

        await _ours.WriteTextAsync(LargeText).WaitAsync(Limit);
        await _ours.WriteTextAsync("newer").WaitAsync(Limit);

        await last.Task.WaitAsync(Limit);
        seen.Should().OnlyContain(t => t == "newer" || t == LargeText);
        (await _other.ReadTextAsync().WaitAsync(Limit)).Should().Be("newer");
    }

    [X11Fact]
    public async Task A_program_that_quits_takes_its_text_along_and_we_go_on()
    {
        Start();
        var change = NextChange(_ours);
        await _other.WriteTextAsync("gone").WaitAsync(Limit);
        await change;
        _other.Dispose();

        (await _ours.ReadTextAsync().WaitAsync(Limit)).Should().BeNull();
        await _ours.WriteTextAsync("ours").WaitAsync(Limit);
        (await _ours.ReadTextAsync().WaitAsync(Limit)).Should().Be("ours");
        _ours.Status.IsAvailable.Should().BeTrue();
    }

    [X11Fact]
    public async Task It_can_be_stopped_and_started_again()
    {
        Start();
        _ours.Stop();
        _ours.Status.IsAvailable.Should().BeFalse();

        _ours.Start();
        await _ours.WriteTextAsync("again").WaitAsync(Limit);

        (await _other.ReadTextAsync().WaitAsync(Limit)).Should().Be("again");
    }
}
