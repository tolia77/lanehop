using System;
using System.Collections.Generic;
using System.Linq;
using Desktop.Services;
using Desktop.Services.Interfaces;

namespace Desktop.Models;

/// <summary>
/// Tracks currently held keyboard keys and mouse buttons, and which source holds them.
/// Releases them when the viewer no longer can: the connection or the picture is lost, or a
/// permission is withdrawn. Thread-safe: that happens on other threads than command processing.
/// </summary>
public class InputStateTracker
{
    private readonly HashSet<(InputSource Source, ushort Item)> _heldKeys = new();
    private readonly HashSet<(InputSource Source, int Item)> _heldButtons = new();
    private readonly object _lock = new();
    private readonly LogService _log;

    public InputStateTracker(LogService log)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>
    /// Presses a key. Pressed and recorded as one step, so that a release from another thread comes
    /// either before the press or after it, and never misses it. A press that fails is not recorded:
    /// there is nothing to release. The same step asks whether the source may still press, so that no
    /// press follows the release at its end.
    /// </summary>
    /// <exception cref="InputRefusedException">The source has ended, or its viewer may not do this.</exception>
    public void KeyDown(ushort vk, IKeyboardService keyboard, InputSource source)
    {
        lock (_lock)
        {
            Require(source, "keyboard.keyDown");
            keyboard.KeyDown(vk);
            _heldKeys.Add((source, vk));
        }
    }

    /// <summary>Releases a key, whoever pressed it.</summary>
    /// <exception cref="InputRefusedException">See <see cref="KeyDown"/>.</exception>
    public void KeyUp(ushort vk, IKeyboardService keyboard, InputSource source)
    {
        lock (_lock)
        {
            Require(source, "keyboard.keyUp");
            _heldKeys.RemoveWhere(held => held.Item == vk);
            keyboard.KeyUp(vk);
        }
    }

    /// <summary>Presses a mouse button, as one step like <see cref="KeyDown"/>.</summary>
    public void MouseDown(int button, IMouseService mouse, InputSource source)
    {
        lock (_lock)
        {
            Require(source, "mouse.down");
            mouse.MouseDown(button);
            _heldButtons.Add((source, button));
        }
    }

    /// <summary>Releases a mouse button, like <see cref="KeyUp"/>.</summary>
    public void MouseUp(int button, IMouseService mouse, InputSource source)
    {
        lock (_lock)
        {
            Require(source, "mouse.up");
            _heldButtons.RemoveWhere(held => held.Item == button);
            mouse.MouseUp(button);
        }
    }

    private static void Require(InputSource source, string command)
    {
        if (!source.Allows(command)) throw new InputRefusedException();
    }

    /// <summary>
    /// Releases what one source holds. A key or button that another source holds too stays down.
    /// </summary>
    public void Release(InputSource source, IKeyboardService keyboard, IMouseService mouse)
    {
        lock (_lock)
        {
            Release(_heldKeys, keyboard.KeyUp, "keys", source);
            Release(_heldButtons, mouse.MouseUp, "mouse buttons", source);
        }
    }

    /// <summary>
    /// Release all held keys and mouse buttons. Called when the viewer can no longer release them,
    /// to prevent stuck inputs on the remote machine.
    /// </summary>
    public void ReleaseAll(IKeyboardService keyboard, IMouseService mouse)
    {
        ReleaseKeys(keyboard);
        ReleaseButtons(mouse);
    }

    public void ReleaseKeys(IKeyboardService keyboard)
    {
        lock (_lock) Release(_heldKeys, keyboard.KeyUp, "keys");
    }

    public void ReleaseButtons(IMouseService mouse)
    {
        lock (_lock) Release(_heldButtons, mouse.MouseUp, "mouse buttons");
    }

    /// <param name="source">Whose; everybody's when null.</param>
    private void Release<T>(
        HashSet<(InputSource Source, T Item)> held, Action<T> release, string what, InputSource? source = null)
    {
        bool Ends((InputSource Source, T Item) h) => source is null || h.Source == source;
        var items = held.Where(Ends).Select(h => h.Item).Distinct()
            .Where(item => !held.Any(h => !Ends(h) && Equals(h.Item, item)));
        if (items.Count() is > 0 and var count) _log.Info($"InputStateTracker: releasing {count} held {what}");

        foreach (var item in items)
        {
            try
            {
                release(item);
            }
            catch (Exception ex)
            {
                _log.Warning($"InputStateTracker: failed to release one of the held {what}: {ex.Message}");
            }
        }

        held.RemoveWhere(Ends);
    }
}
