using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Desktop.Services;
using Desktop.Services.Display;

namespace Desktop.Platform.Windows;

/// <summary>
/// Follows the console's display state. Windows calls back directly, so no window is needed, and
/// tells the current state right after registering.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsDisplayPower : IDisplayPower
{
    private static readonly Guid ConsoleDisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");

    private readonly LogService _log;
    // Kept here because Windows holds only a bare pointer to it.
    private readonly PowerCallback _callback;
    private IntPtr _registration;
    private volatile bool _asleep;

    public WindowsDisplayPower(LogService log)
    {
        _log = log;
        _callback = OnPowerSetting;
        var recipient = new DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS { Callback = _callback };
        uint error = PowerSettingRegisterNotification(
            in ConsoleDisplayState, DEVICE_NOTIFY_CALLBACK, in recipient, out _registration);
        if (error != 0) throw new Win32Exception((int)error);
    }

    public bool IsAsleep => _asleep;

    // Called on a Windows thread: an exception here would end the process.
    private uint OnPowerSetting(IntPtr context, uint type, IntPtr setting)
    {
        try
        {
            if (type != PBT_POWERSETTINGCHANGE || setting == IntPtr.Zero) return 0;
            var header = Marshal.PtrToStructure<POWERBROADCAST_SETTING>(setting);
            if (header.PowerSetting != ConsoleDisplayState || header.DataLength < sizeof(int)) return 0;

            // 0 is off, 1 is on, 2 is dimmed: a dimmed monitor still shows its picture.
            _asleep = header.Data == 0;
            _log.Info($"WindowsDisplayPower: monitor state {header.Data}");
        }
        catch
        {
            // The state stays as it was.
        }
        return 0;
    }

    public void Dispose()
    {
        if (_registration == IntPtr.Zero) return;
        PowerSettingUnregisterNotification(_registration);
        _registration = IntPtr.Zero;
    }

    private const uint DEVICE_NOTIFY_CALLBACK = 2;
    private const uint PBT_POWERSETTINGCHANGE = 0x8013;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint PowerCallback(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
    {
        public PowerCallback Callback;
        public IntPtr Context;
    }

    /// <summary>The data has the length given; for the display state it is one number.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct POWERBROADCAST_SETTING
    {
        public Guid PowerSetting;
        public uint DataLength;
        public int Data;
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerSettingRegisterNotification(
        in Guid settingGuid, uint flags, in DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS recipient, out IntPtr registration);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSettingUnregisterNotification(IntPtr registration);
}
