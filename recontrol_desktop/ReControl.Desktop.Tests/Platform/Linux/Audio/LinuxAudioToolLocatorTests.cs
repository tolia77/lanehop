using System.Collections.Generic;
using System.Linq;
using ReControl.Desktop.Platform.Linux.Audio;
using Xunit;

namespace ReControl.Desktop.Tests.Platform.Linux.Audio;

public class LinuxAudioToolLocatorTests
{
    private static LinuxAudioToolLocator Locator(string? path, params string[] executables)
    {
        var set = new HashSet<string>(executables);
        return new LinuxAudioToolLocator(path, set.Contains);
    }

    [Fact]
    public void ParecAndPactlSelectPulseProtocol()
    {
        var tools = Locator("/usr/local/bin:/usr/bin", "/usr/bin/parec", "/usr/bin/pactl", "/usr/bin/pw-record").Locate();
        Assert.Equal(LinuxCaptureBackend.PulseProtocol, tools.Backend);
        Assert.Equal("/usr/bin/parec", tools.Parec);
        Assert.Equal("/usr/bin/pactl", tools.Pactl);
        Assert.Equal("/usr/bin/pw-record", tools.PwRecord);
    }

    [Fact]
    public void ParecWithoutPactlFallsBackToPwRecord()
    {
        var tools = Locator("/usr/bin", "/usr/bin/parec", "/usr/bin/pw-record").Locate();
        Assert.Equal(LinuxCaptureBackend.PipeWireNative, tools.Backend);
        Assert.Equal("/usr/bin/pw-record", tools.PwRecord);
    }

    [Fact]
    public void OnlyPwRecordSelectsPipeWireNative()
    {
        Assert.Equal(LinuxCaptureBackend.PipeWireNative, Locator("/usr/bin", "/usr/bin/pw-record").Locate().Backend);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("bin:./tools:")]
    [InlineData("/usr/bin")]
    public void NothingUsableIsNone(string? path)
    {
        // Relative entries are skipped even if they would contain the tools.
        var tools = Locator(path, "bin/parec", "bin/pactl", "./tools/pw-record").Locate();
        Assert.Equal(LinuxCaptureBackend.None, tools.Backend);
    }

    [Fact]
    public void FirstPathEntryWins()
    {
        var tools = Locator("/opt/a:/usr/bin", "/opt/a/parec", "/usr/bin/parec", "/usr/bin/pactl").Locate();
        Assert.Equal("/opt/a/parec", tools.Parec);
        Assert.Equal("/usr/bin/pactl", tools.Pactl);
    }

    [Fact]
    public void FromEnvironmentNeverThrows()
    {
        var tools = LinuxAudioToolLocator.FromEnvironment().Locate();
        Assert.Contains(tools.Backend, System.Enum.GetValues<LinuxCaptureBackend>().ToList());
    }
}
