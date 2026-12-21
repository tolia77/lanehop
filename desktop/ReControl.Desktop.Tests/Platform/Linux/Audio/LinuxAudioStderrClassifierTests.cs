using ReControl.Desktop.Platform.Linux.Audio;
using ReControl.Desktop.Services.Audio;
using Xunit;

namespace ReControl.Desktop.Tests.Platform.Linux.Audio;

public class LinuxAudioStderrClassifierTests
{
    [Theory]
    [InlineData("Connection failure: Connection refused")]
    [InlineData("pa_context_connect() failed: Connection refused")]
    [InlineData("CONNECTION FAILURE: timeout")]
    [InlineData("error: failed to connect: Host is down")]
    [InlineData("error: pw_context_connect() failed: Host is down")]
    public void ServerUnreachable(string line)
    {
        Assert.Equal(AudioUnavailableReason.AudioServiceUnavailable, LinuxAudioStderrClassifier.Classify(new[] { line }));
    }

    [Theory]
    [InlineData("Stream error: No such entity")]
    [InlineData("Device does not exist")]
    [InlineData("error: target not found")]
    public void NoDevice(string line)
    {
        Assert.Equal(AudioUnavailableReason.NoDevice, LinuxAudioStderrClassifier.Classify(new[] { "noise", line }));
    }

    [Fact]
    public void EmptyOrUnknownIsError()
    {
        Assert.Equal(AudioUnavailableReason.Error, LinuxAudioStderrClassifier.Classify(System.Array.Empty<string>()));
        Assert.Equal(AudioUnavailableReason.Error, LinuxAudioStderrClassifier.Classify(new[] { "Segmentation fault" }));
    }
}
