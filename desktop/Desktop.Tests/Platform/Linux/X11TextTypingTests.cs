using Desktop.Platform.Linux;
using FluentAssertions;

namespace Desktop.Tests.Platform.Linux;

/// <summary>Typing text on X11, without an X server: which key means what, and when.</summary>
public sealed class X11TextTypingTests
{
    private readonly Dictionary<int, uint> _meanings = [];
    private readonly Queue<int> _unread = new();
    private readonly List<uint> _received = [];
    private int _failAtPress = int.MaxValue;
    private int _presses;

    private void Type(string text, params int[] emptyKeys) => LinuxKeyboardService.TypeInGroups(
        Keysyms.FromText(text), emptyKeys, (key, keysym) => _meanings[key] = keysym, Press, Wait);

    private void Press(IReadOnlyList<int> keys)
    {
        if (++_presses == _failAtPress) throw new InvalidOperationException("the X server is gone");
        foreach (int key in keys) _unread.Enqueue(key);
    }

    /// <summary>Only now does the application handle the keys and ask for their meaning.</summary>
    private void Wait(int ms)
    {
        ms.Should().BePositive();
        while (_unread.TryDequeue(out int key)) _received.Add(_meanings[key]);
    }

    private string Received => string.Concat(_received.Select(FakeDesktop.Character));

    [Theory]
    [InlineData("Привіт, Її Ґґ Hello @# é € 漢字 😀")]
    [InlineData("ннaaЖЖжж")]
    [InlineData("П")]
    [InlineData("a\tb\n")]
    public void An_application_that_handles_keys_later_gets_the_text(string text)
    {
        Type(text, [.. Enumerable.Range(240, 15)]);

        Received.Should().Be(text);
        _unread.Should().BeEmpty();
    }

    [Fact]
    public void One_unused_key_is_enough()
    {
        Type("аабв", 248);

        Received.Should().Be("аабв");
    }

    [Fact]
    public void Keys_have_no_meaning_afterwards()
    {
        Type("Привіт світ", [.. Enumerable.Range(240, 15)]);

        _meanings.Values.Should().OnlyContain(keysym => keysym == 0);
    }

    [Fact]
    public void Keys_have_no_meaning_after_a_failure_either()
    {
        _failAtPress = 1;

        this.Invoking(t => t.Type("абв", 247, 248, 249)).Should().Throw<InvalidOperationException>();

        _meanings.Values.Should().HaveCount(3).And.OnlyContain(keysym => keysym == 0);
    }
}
