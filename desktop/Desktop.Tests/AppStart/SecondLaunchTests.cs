using Desktop.Services.Interfaces;
using FluentAssertions;

namespace Desktop.Tests.AppStart;

/// <summary>What a launch does, depending on whether the app already runs.</summary>
public class SecondLaunchTests
{
    [Theory]
    [InlineData]
    [InlineData("--minimized")]
    [InlineData("--no-window")]
    [InlineData("--login-screen")]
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

    [Theory]
    [InlineData("--minimized")]
    [InlineData("--no-window")]
    [InlineData("--login-screen")]
    public void A_second_copy_that_shows_no_window_only_exits(string argument)
    {
        var instance = new Instance(isFirst: false);

        Program.ShouldStart(instance, [argument]).Should().BeFalse();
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
