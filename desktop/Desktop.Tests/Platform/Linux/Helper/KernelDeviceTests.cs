using System.Runtime.InteropServices;
using FluentAssertions;
using HelperProtocol;
using ScreenHelper;

namespace Desktop.Tests.Platform.Linux.Helper;

/// <summary>
/// Real virtual devices. Only in a privileged container: on a desktop these events would arrive in
/// whatever is open there.
/// </summary>
public sealed class KernelDeviceFactAttribute : FactAttribute
{
    public KernelDeviceFactAttribute()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/.dockerenv") || !File.Exists("/dev/uinput")
            || !Environment.IsPrivilegedProcess)
            Skip = "needs a privileged container";
    }
}

public class KernelDeviceTests
{
    [KernelDeviceFact]
    public void The_kernel_passes_on_what_the_viewer_does_and_removes_the_devices_afterwards()
    {
        var input = new VirtualInput(KernelDevice.OpenBoth(), new HeldKeys());
        try
        {
            using var keyboard = Reader(KernelDevice.KeyboardName);
            using var pointer = Reader(KernelDevice.PointerName);

            input.Apply([InputEvent.Key(42, true), InputEvent.Key(42, false)]).Should().BeTrue();
            input.Apply(
            [
                InputEvent.Position(100, 65535), InputEvent.Button(PointerButton.Right, true), InputEvent.Wheel(-2),
                InputEvent.Position(100, 65535),
            ]).Should().BeTrue();

            Read(keyboard).Should().Equal(new DeviceEvent(1, 42, 1), new DeviceEvent(1, 42, 0));
            Read(pointer).Should().Equal(
                new(3, 0, 100), new(3, 1, 65535), new(1, 0x111, 1), new(2, 8, -2), new(2, 11, -240),
                new(3, 0, 36), new(3, 0, 100));
        }
        finally
        {
            input.Dispose();
        }
        SpinWait.SpinUntil(() => EventFile(KernelDevice.KeyboardName) is null, 2000).Should().BeTrue();
        EventFile(KernelDevice.PointerName).Should().BeNull();
    }

    private static string? EventFile(string name) => Directory.GetDirectories("/sys/class/input", "event*")
        .FirstOrDefault(d => File.Exists($"{d}/device/name") && File.ReadAllText($"{d}/device/name").Trim() == name);

    /// <summary>Containers have no service that creates the device files.</summary>
    private static FileStream Reader(string name)
    {
        var number = File.ReadAllText(EventFile(name) + "/dev").Trim().Split(':').Select(ulong.Parse).ToArray();
        string path = Path.Combine(Path.GetTempPath(), "desktop-tests-" + Path.GetRandomFileName());
        const uint characterDevice = 0x2000 | 0x180; // rw for the owner
        mknod(path, characterDevice, number[0] << 8 | (number[1] & 0xFF) | (number[1] & ~0xFFUL) << 12).Should().Be(0);
        try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 0); }
        finally { File.Delete(path); }
    }

    /// <summary>Everything that has arrived, without the marks between changes.</summary>
    private static List<DeviceEvent> Read(FileStream device)
    {
        var data = new byte[24 * 64];
        int length = device.Read(data);
        return Enumerable.Range(0, length / 24)
            .Select(i => data.AsSpan(i * 24 + 16, 8).ToArray())
            .Select(e => new DeviceEvent(BitConverter.ToUInt16(e), BitConverter.ToUInt16(e, 2), BitConverter.ToInt32(e, 4)))
            .Where(e => e.Type != 0).ToList();
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int mknod([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode, ulong device);
}
