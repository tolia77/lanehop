using System.Buffers.Binary;
using Desktop.Platform.Linux.Sharing;
using Desktop.Services.Video;
using Desktop.Tests.Services.Display;
using FluentAssertions;
using Desktop.Tests.Platform.Linux.Helper;
using HelperProtocol;

namespace Desktop.Tests.Platform.Linux.Sharing;

/// <summary>The small parts of sharing that need no desktop.</summary>
public sealed class SharingPartsTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("desktop-tests-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private void Connector(string name, string status, string power)
    {
        var connector = Directory.CreateDirectory(Path.Combine(_directory, name)).FullName;
        File.WriteAllText(Path.Combine(connector, "status"), status + "\n");
        File.WriteAllText(Path.Combine(connector, "dpms"), power + "\n");
    }

    [Theory]
    [InlineData("On", "Off", false)]
    [InlineData("Off", "On", true)] // the second one is not connected
    [InlineData("Off", "Off", true)]
    public void Monitors_sleep_when_no_connected_one_is_on(string connected, string disconnected, bool asleep)
    {
        Connector("card1-eDP-1", "connected", connected);
        Connector("card1-HDMI-A-1", "disconnected", disconnected);
        Directory.CreateDirectory(Path.Combine(_directory, "card1"));

        new KernelDisplayPower(_directory).IsAsleep.Should().Be(asleep);
    }

    [Fact]
    public void Monitors_that_are_not_listed_count_as_on()
    {
        new KernelDisplayPower(_directory).IsAsleep.Should().BeFalse();
        new KernelDisplayPower(Path.Combine(_directory, "none")).IsAsleep.Should().BeFalse();
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("{}")]
    [InlineData("null")]
    public void An_unreadable_permission_is_none(string content)
    {
        string path = Path.Combine(_directory, "sharing.json");
        File.WriteAllText(path, content);

        new SharingPermissionStore(path, TestLog.Create()).Load().Should().BeNull();
    }

    [Fact]
    public void A_permission_replaces_the_one_before_and_can_be_forgotten()
    {
        string path = Path.Combine(_directory, "new", "sharing.json");
        var store = new SharingPermissionStore(path, TestLog.Create());
        store.Save(null); // there is nothing yet, not even the directory

        store.Save(new SharingPermission("one", true));
        store.Save(new SharingPermission("two", false));
        store.Load().Should().Be(new SharingPermission("two", false));

        store.Save(null);
        store.Load().Should().BeNull();
        Directory.GetFiles(Path.GetDirectoryName(path)!).Should().BeEmpty();
    }

    [Theory]
    [InlineData("KDE", 15)]
    [InlineData("GNOME", 1)]
    [InlineData(null, 1)]
    public void The_wheel_moves_by_what_the_desktop_calls_a_click(string? desktop, int step) =>
        DesktopPortal.WheelStepFor(desktop).Should().Be(step);

    [Fact]
    public unsafe void Parameters_are_whole_and_can_be_read_back()
    {
        foreach (var pod in new[] { PipeWirePods.AcceptedFormats(), PipeWirePods.AcceptedBuffers(), PipeWirePods.WantedHeader() })
        {
            (pod.Length % 8).Should().Be(0);
            BinaryPrimitives.ReadUInt32LittleEndian(pod).Should().Be((uint)pod.Length - 8);
        }

        fixed (byte* formats = PipeWirePods.AcceptedFormats())
        {
            PipeWirePods.Read(formats, PipeWirePods.VideoSize).Should().Be((1920u, 1080u));
            PipeWirePods.Read(formats, 0x20001).Should().Be((8u, 0u));
            PipeWirePods.Read(formats, 12345).Should().BeNull();
        }
    }

    [Fact]
    public void A_frame_that_is_offered_twice_is_never_written_while_somebody_has_it()
    {
        var frames = new FrameExchange();
        ScreenFrame Write()
        {
            var frame = frames.BeginWriting(2, 1, 8);
            frames.EndWriting();
            return frame;
        }
        var offered = new ScreenFrame(2, 1, 8);

        Write();
        frames.Take(offered).Should().NotBeNull();
        Write().Should().BeSameAs(offered); // that is what it was offered for
        frames.Take(offered).Should().BeSameAs(offered);
        frames.BeginWriting(2, 1, 8).Should().NotBeSameAs(offered); // the caller has it now
        frames.EndWriting();

        // The same while it is being written.
        frames.Take(offered);
        Write();
        var writing = frames.BeginWriting(2, 1, 8);
        frames.Take(writing).Should().NotBeNull().And.NotBeSameAs(writing);
        frames.EndWriting();
        frames.BeginWriting(2, 1, 8).Should().NotBeSameAs(writing);
    }

    [Theory]
    [InlineData(new ushort[] { 29, 56, 59 }, true)]   // Ctrl+Alt+F1
    [InlineData(new ushort[] { 97, 100, 88 }, true)]  // the right ones and F12
    [InlineData(new ushort[] { 56, 99 }, true)]       // Alt+PrintScreen
    [InlineData(new ushort[] { 29, 59 }, false)]
    [InlineData(new ushort[] { 56, 62 }, false)]      // Alt+F4
    [InlineData(new ushort[] { 29, 56, 183 }, false)] // F13
    public void Reserved_combinations(ushort[] held, bool reserved) =>
        ReservedKeys.Contains(held.ToHashSet()).Should().Be(reserved);

    [LinuxFact]
    public void Who_is_in_front_can_be_asked_anywhere() =>
        ((Action)(() => SeatState.IsUserInFront())).Should().NotThrow();

    [LinuxFact]
    public async Task Without_a_desktop_the_problem_is_named_in_time()
    {
        var search = new DesktopPortal().FindProblemAsync();

        (await search.WaitAsync(TimeSpan.FromSeconds(4))).Should().NotBeNull();
    }
}
