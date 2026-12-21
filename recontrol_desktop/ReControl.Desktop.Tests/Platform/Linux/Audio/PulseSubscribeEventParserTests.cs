using ReControl.Desktop.Platform.Linux.Audio;
using Xunit;

namespace ReControl.Desktop.Tests.Platform.Linux.Audio;

public class PulseSubscribeEventParserTests
{
    [Fact]
    public void ParsesServerChange()
    {
        var e = PulseSubscribeEventParser.Parse("Event 'change' on server #4294967295");
        Assert.Equal(new PulseEvent("change", "server", 4294967295u), e);
        Assert.True(PulseSubscribeEventParser.TriggersSinkRecheck(e!));
    }

    [Fact]
    public void ParsesSinkRemove()
    {
        var e = PulseSubscribeEventParser.Parse("Event 'remove' on sink #57\r");
        Assert.Equal(new PulseEvent("remove", "sink", 57u), e);
        Assert.True(PulseSubscribeEventParser.TriggersSinkRecheck(e!));
    }

    [Theory]
    [InlineData("Event 'change' on sink-input #812")]
    [InlineData("Event 'new' on sink #3")]
    [InlineData("Event 'remove' on source #9")]
    [InlineData("Event 'change' on sink #3")]
    public void OtherEventsDoNotTrigger(string line)
    {
        var e = PulseSubscribeEventParser.Parse(line);
        Assert.NotNull(e);
        Assert.False(PulseSubscribeEventParser.TriggersSinkRecheck(e!));
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("Event 'change' on server")]
    [InlineData("Event 'change' on server #abc")]
    public void GarbageIsNull(string line)
    {
        Assert.Null(PulseSubscribeEventParser.Parse(line));
    }
}
