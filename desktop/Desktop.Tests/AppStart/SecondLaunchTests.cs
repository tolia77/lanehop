using Desktop.Services.Interfaces;
using FluentAssertions;

namespace Desktop.Tests.AppStart;

/// <summary>What a launch does, depending on whether the app already runs.</summary>
public class SecondLaunchTests
{
    [Theory]
    [InlineData]
    [InlineData("--minimized")]
    public void The_first_copy_starts(params string[] args)
    {
        var instance = new Instance(isFirst: true);

        Program.ShouldStart(instance, args).Should().BeTrue();
        instance.Activations.Should().Be(0);
    }

    [Fact]
    public void A_second_copy_asks_for_the_running_window_and_exits()
    {
        var instance = new Instance(isFirst: false);

        Program.ShouldStart(instance, []).Should().BeFalse();
        instance.Activations.Should().Be(1);
    }

    [Fact]
    public void A_second_minimised_copy_only_exits()
    {
        var instance = new Instance(isFirst: false);

        Program.ShouldStart(instance, ["--minimized"]).Should().BeFalse();
        instance.Activations.Should().Be(0);
    }

    private sealed class Instance(bool isFirst) : ISingleInstance
    {
        public int Activations { get; private set; }
        public bool TryClaim() => isFirst;
        public void ActivateRunningCopy() => Activations++;
        public void OnActivationRequested(Action callback) { }
        public void Dispose() { }
    }
}
