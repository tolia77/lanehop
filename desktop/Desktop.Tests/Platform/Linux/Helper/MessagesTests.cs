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
    public void Input_arrives_as_it_was_sent()
    {
        InputEvent[] events =
        [
            InputEvent.Key(30, true), InputEvent.Button(PointerButton.Middle, false), InputEvent.Wheel(-3),
            InputEvent.Position(0, 65535),
        ];
        var message = Messages.InputRequest(events);

        Messages.ReadRequest(message).Should().Be(RequestKind.Input);
        Messages.ReadInput(message).Should().Equal(events);
        Messages.ReadInput(Messages.InputRequest()).Should().BeEmpty();
    }

    [Fact]
    public void The_largest_input_request_fits_its_limit()
    {
        var most = new InputEvent[Messages.MaxEvents];
        Array.Fill(most, InputEvent.Position(1, 2));

        Messages.InputRequest(most).Length.Should().Be(Messages.MaxRequestSize);
        FluentActions.Invoking(() => Messages.InputRequest([.. most, most[0]])).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Broken_input_is_refused()
    {
        var message = Messages.InputRequest(InputEvent.Key(30, true), InputEvent.Wheel(1));
        void ShouldBeRefused(byte[] broken) => FluentActions.Invoking(() => Messages.ReadInput(broken))
            .Should().Throw<InvalidDataException>().Which.Message.Should().NotContain("30");

        for (int length = 4; length < message.Length; length++) ShouldBeRefused(message[..length]);
        ShouldBeRefused([.. message, 0]);
        byte[] tooMany = [.. message];
        tooMany[4] = Messages.MaxEvents + 1;
        ShouldBeRefused(tooMany);
        foreach (var e in new InputEvent[]
        {
            new((InputEventKind)9, 1, 1), new(InputEventKind.Key, 30, 2), new(InputEventKind.Button, 3, 1),
            new(InputEventKind.Wheel, 0, InputEvent.MaxClicks + 1), new(InputEventKind.Position, 1, 65536),
            new(InputEventKind.Position, 1, -1),
        })
            ShouldBeRefused(Messages.InputRequest(e));
    }

    [Fact]
    public void An_event_does_not_tell_what_it_is() =>
        $"{InputEvent.Key(30, true)}".Should().Be(nameof(InputEvent));

    [Fact]
    public void Another_version_is_recognized_whatever_follows()
    {
        byte[] message = [99, 0, 0, 0, 1, 2, 3];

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
