using FluentAssertions;
using HelperProtocol;
using ScreenHelper;

namespace Desktop.Tests.Platform.Linux.Helper;

/// <summary>Which of several graphics cards gives the picture. The cards are made up.</summary>
public sealed class CardPictureSourceTests
{
    private static readonly Picture Shown = new(100, 50, 128, "DP-1", 1, []);

    private static Picture? Unreadable() => throw new IOException("reading a buffer failed");

    [Fact]
    public void An_unreadable_card_does_not_hide_a_readable_one() =>
        CardPictureSource.FirstPicture([Unreadable, () => null, () => Shown]).Should().BeSameAs(Shown);

    [Fact]
    public void Without_any_picture_the_unreadable_card_counts() =>
        FluentActions.Invoking(() => CardPictureSource.FirstPicture([Unreadable, () => null])).Should().Throw<IOException>();

    [Fact]
    public void Dark_monitors_are_no_problem() => CardPictureSource.FirstPicture([() => null, () => null]).Should().BeNull();
}
