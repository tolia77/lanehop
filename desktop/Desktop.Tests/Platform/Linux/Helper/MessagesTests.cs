using FluentAssertions;
using HelperProtocol;

namespace Desktop.Tests.Platform.Linux.Helper;

/// <summary>The bytes both sides exchange.</summary>
public class MessagesTests
{
    // Never opened, so nothing may close them.
    private static readonly int[] Descriptors = [1001, 1002, 1003];

    [Fact]
    public void A_picture_arrives_as_it_was_sent()
    {
        var sent = Pictures.With(Descriptors);

        var (message, descriptors) = Messages.Reply(sent);
        var (status, picture) = Messages.ReadReply(message, descriptors);

        status.Should().Be(ReplyStatus.Ok);
        descriptors.Should().Equal(Descriptors);
        picture.Should().BeEquivalentTo(sent, options => options.WithStrictOrdering());
    }

    [Theory]
    [InlineData(ReplyStatus.Ok)]
    [InlineData(ReplyStatus.NoPicture)]
    [InlineData(ReplyStatus.OtherUser)]
    public void An_answer_without_a_picture_keeps_its_status(ReplyStatus status) =>
        Messages.ReadReply(Messages.Reply(status), []).Should().Be((status, (Picture?)null));

    [Fact]
    public void Requests_arrive_and_unknown_ones_are_refused()
    {
        Messages.ReadRequest(Messages.Request(RequestKind.Picture)).Should().Be(RequestKind.Picture);
        FluentActions.Invoking(() => Messages.ReadRequest(Messages.Request((RequestKind)99)))
            .Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void Another_version_is_recognized_whatever_follows()
    {
        byte[] message = [2, 0, 0, 0, 1, 2, 3];

        Messages.ReadRequest(message).Should().BeNull();
        Messages.ReadReply(message, []).Status.Should().Be(ReplyStatus.OtherVersion);
    }

    [Fact]
    public void A_damaged_picture_is_refused()
    {
        var (message, descriptors) = Messages.Reply(Pictures.With(Descriptors));

        for (int length = 5; length < message.Length; length++)
            FluentActions.Invoking(() => Messages.ReadReply(message.AsSpan(0, length), descriptors))
                .Should().Throw<InvalidDataException>();
        FluentActions.Invoking(() => Messages.ReadReply(message, descriptors[..2])).Should().Throw<InvalidDataException>();
        FluentActions.Invoking(() => Messages.ReadReply(message, [.. descriptors, 1004])).Should().Throw<InvalidDataException>();
    }
}
