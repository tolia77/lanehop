using ReControl.Desktop.Platform.Linux.Audio;
using Xunit;

namespace ReControl.Desktop.Tests.Platform.Linux.Audio;

public class PactlInfoParserTests
{
    private const string PulseSample = """
        Server String: /run/user/1000/pulse/native
        Library Protocol Version: 35
        Server Protocol Version: 35
        Is Local: yes
        Client Index: 12
        Tile Size: 65472
        User Name: alice
        Host Name: ubuntu2204
        Server Name: pulseaudio
        Server Version: 15.99.1
        Default Sample Specification: s16le 2ch 44100Hz
        Default Channel Map: front-left,front-right
        Default Sink: alsa_output.pci-0000_00_1f.3.analog-stereo
        Default Source: alsa_input.pci-0000_00_1f.3.analog-stereo
        Cookie: 9a3c:12fe
        """;

    private const string PipeWireSample =
        "Server String: /run/user/1000/pulse/native\r\n" +
        "Server Name: PulseAudio (on PipeWire 1.0.5)\r\n" +
        "Server Version: 15.0.0\r\n" +
        "Default Sink: bluez_output.AA_BB_CC_DD_EE_FF.1\r\n";

    [Fact]
    public void ParsesPulseAudio()
    {
        var info = PactlInfoParser.Parse(PulseSample);
        Assert.NotNull(info);
        Assert.Equal("pulseaudio", info!.ServerName);
        Assert.Equal("alsa_output.pci-0000_00_1f.3.analog-stereo", info.DefaultSink);
    }

    [Fact]
    public void ParsesPipeWireWithCrlf()
    {
        var info = PactlInfoParser.Parse(PipeWireSample);
        Assert.NotNull(info);
        Assert.Equal("PulseAudio (on PipeWire 1.0.5)", info!.ServerName);
        Assert.Equal("bluez_output.AA_BB_CC_DD_EE_FF.1", info.DefaultSink);
    }

    [Theory]
    [InlineData("Server Name: pulseaudio\nDefault Sink: @DEFAULT_SINK@\n")]
    [InlineData("Server Name: pulseaudio\nDefault Sink: \n")]
    [InlineData("Server Name: pulseaudio\n")]
    public void MissingSinkIsNull(string stdout)
    {
        var info = PactlInfoParser.Parse(stdout);
        Assert.NotNull(info);
        Assert.Null(info!.DefaultSink);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Default Sink: foo\n")]
    [InlineData("Connection failure: Connection refused")]
    public void NoServerNameIsNull(string stdout)
    {
        Assert.Null(PactlInfoParser.Parse(stdout));
    }

    [Fact]
    public void TrimsExtraWhitespace()
    {
        var info = PactlInfoParser.Parse("Server Name:    pulseaudio   \nDefault Sink:   sink0  \nWeird line\n");
        Assert.Equal("pulseaudio", info!.ServerName);
        Assert.Equal("sink0", info.DefaultSink);
    }
}
