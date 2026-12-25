using HelperProtocol;

namespace ScreenHelper;

/// <summary>One change that a device reports, in the kernel's numbers.</summary>
internal readonly record struct DeviceEvent(ushort Type, ushort Code, int Value);

/// <summary>A device made by this program. It is there until it is disposed, or this process ends.</summary>
internal interface IVirtualDevice : IDisposable
{
    /// <summary>Reports changes that happened at the same moment. Throws <see cref="IOException"/>.</summary>
    void Report(params ReadOnlySpan<DeviceEvent> changes);
}

/// <summary>
/// The virtual keyboard and mouse of one connection. Releases what they hold when disposed. Never
/// says which key or place it was about, not even in an exception.
/// </summary>
internal sealed class VirtualInput : IDisposable
{
    public const ushort KeyType = 1, RelativeType = 2, AbsoluteType = 3;
    public const ushort AbsoluteX = 0, AbsoluteY = 1;
    public const ushort Wheel = 8, WheelFine = 11;
    public const int WheelFineStep = 120;

    /// <summary>About two pixels: enough for a desktop to see a movement.</summary>
    private const int Nudge = 64;

    /// <summary>The kernel's numbers of the buttons, by <see cref="PointerButton"/>.</summary>
    public static readonly IReadOnlyList<ushort> Buttons = [0x110, 0x111, 0x112];

    private readonly IVirtualDevice _keyboard, _pointer;
    private readonly HeldKeys _heldKeys;
    private readonly HashSet<ushort> _heldButtons = [];
    private int _x, _y; // a new device is at 0, 0
    private bool _disposed;

    /// <summary>Takes over the devices.</summary>
    /// <param name="heldKeys">Shared by all connections.</param>
    public VirtualInput((IVirtualDevice Keyboard, IVirtualDevice Pointer) devices, HeldKeys heldKeys)
    {
        (_keyboard, _pointer) = devices;
        _heldKeys = heldKeys;
    }

    /// <summary>Throws when a request asks for a key that the keyboard does not have.</summary>
    public static void Check(IReadOnlyList<InputEvent> events)
    {
        if (events.Any(e => e.Kind == InputEventKind.Key && !KeyList.All.Contains(e.Code)))
            throw new InvalidDataException("a key that is not on the list");
    }

    /// <summary>
    /// Passes on events that passed <see cref="Check"/>. Returns false when a key was left out
    /// because of a reserved combination.
    /// </summary>
    public bool Apply(IReadOnlyList<InputEvent> events)
    {
        bool all = true;
        foreach (var e in events)
        {
            bool pressed = e.Value != 0;
            switch (e.Kind)
            {
                case InputEventKind.Key when pressed:
                    all &= _heldKeys.TryPress(this, e.Code, () => _keyboard.Report(new DeviceEvent(KeyType, e.Code, 1)));
                    break;
                case InputEventKind.Key:
                    _heldKeys.Release(this, e.Code, () => _keyboard.Report(new DeviceEvent(KeyType, e.Code, 0)));
                    break;
                case InputEventKind.Button:
                    ushort button = Buttons[e.Code];
                    if (pressed) _heldButtons.Add(button);
                    _pointer.Report(new DeviceEvent(KeyType, button, e.Value));
                    if (!pressed) _heldButtons.Remove(button);
                    break;
                case InputEventKind.Wheel when pressed:
                    _pointer.Report(
                        new DeviceEvent(RelativeType, Wheel, e.Value),
                        new DeviceEvent(RelativeType, WheelFine, e.Value * WheelFineStep));
                    break;
                case InputEventKind.Position:
                    MoveTo(e.Code, e.Value);
                    break;
            }
        }
        return all;
    }

    /// <summary>
    /// The kernel drops a position that did not change, and a sleeping monitor would not wake.
    /// </summary>
    private void MoveTo(int x, int y)
    {
        if ((x, y) == (_x, _y)) Place(x < Nudge ? x + Nudge : x - Nudge, y);
        Place(x, y);
    }

    private void Place(int x, int y)
    {
        _pointer.Report(new DeviceEvent(AbsoluteType, AbsoluteX, x), new DeviceEvent(AbsoluteType, AbsoluteY, y));
        (_x, _y) = (x, y);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Without a keyboard its keys are up as well, so a failure here changes nothing.
        _heldKeys.Remove(this, keys => End(_keyboard, keys));
        End(_pointer, [.. _heldButtons]);
    }

    private static void End(IVirtualDevice device, IReadOnlyList<ushort> held)
    {
        try
        {
            foreach (ushort code in held) device.Report(new DeviceEvent(KeyType, code, 0));
        }
        catch (IOException)
        {
        }
        finally
        {
            device.Dispose();
        }
    }
}
