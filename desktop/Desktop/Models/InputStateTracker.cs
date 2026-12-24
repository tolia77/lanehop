using System;
using System.Collections.Generic;
using Desktop.Services;
using Desktop.Services.Interfaces;

namespace Desktop.Models;

/// <summary>
/// Tracks currently held keyboard keys and mouse buttons.
/// Releases them when the viewer no longer can: the connection or the picture is lost, or a
/// permission is withdrawn. Thread-safe: that happens on other threads than command processing.
/// </summary>
public class InputStateTracker
{
    private readonly HashSet<ushort> _heldKeys = new();
    private readonly HashSet<int> _heldButtons = new();
    private readonly object _lock = new();
    private readonly LogService _log;

    public InputStateTracker(LogService log)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>
    /// Presses a key. Pressed and recorded as one step, so that a release from another thread comes
    /// either before the press or after it, and never misses it. A press that fails is not recorded:
    /// there is nothing to release.
    /// </summary>
    public void KeyDown(ushort vk, IKeyboardService keyboard)
    {
        lock (_lock)
        {
            keyboard.KeyDown(vk);
            _heldKeys.Add(vk);
        }
    }

    public void KeyUp(ushort vk, IKeyboardService keyboard)
    {
        lock (_lock)
        {
            _heldKeys.Remove(vk);
            keyboard.KeyUp(vk);
        }
    }

    /// <summary>Presses a mouse button, as one step like <see cref="KeyDown"/>.</summary>
    public void MouseDown(int button, IMouseService mouse)
    {
        lock (_lock)
        {
            mouse.MouseDown(button);
            _heldButtons.Add(button);
        }
    }

    public void MouseUp(int button, IMouseService mouse)
    {
        lock (_lock)
        {
            _heldButtons.Remove(button);
            mouse.MouseUp(button);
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

    private void Release<T>(HashSet<T> held, Action<T> release, string what)
    {
        if (held.Count == 0) return;
        _log.Info($"InputStateTracker: releasing {held.Count} held {what}");

        foreach (var item in held)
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

        held.Clear();
    }
}
