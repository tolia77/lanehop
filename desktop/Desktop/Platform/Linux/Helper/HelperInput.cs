using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Desktop.Services;
using Desktop.Services.Display;
using HelperProtocol;

namespace Desktop.Platform.Linux.Helper;

/// <summary>
/// Passes mouse and keyboard input to the root service, which has a virtual keyboard and mouse for
/// this connection only: when it ends, the service releases what they hold. Has a connection of its
/// own, so that taking pictures never delays input. Can be used on any thread.
/// </summary>
internal sealed class HelperInput : IDisposable
{
    /// <summary>
    /// How often the service is asked while there is no input. It hangs up after 10 seconds of
    /// silence, and a user switch has to release held keys within a second.
    /// </summary>
    private const int CheckSpacingMs = 500;

    /// <summary>The desktop needs a moment to notice a new device, and events before that are lost.</summary>
    private const int SettleMs = 400;

    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromMilliseconds(HelperClient.ReplyTimeoutMs);

    private readonly HelperClient _client;
    private readonly LogService _log;
    private readonly object _sync = new();
    private readonly AutoResetEvent _changed = new(false);
    private readonly Thread _watcher;
    // Why input is unavailable, or None while it is available.
    private volatile UnavailableReason _reason;
    // The reason that listeners know. Only the watcher uses it.
    private UnavailableReason _reported;
    // Since when the virtual devices exist, or null while they do not.
    private long? _devicesSinceMs;
    // An event was given up without reaching the service. It may have been a release, so the
    // connection has to end. Input counts as unavailable from then on.
    private volatile bool _eventLost;
    private bool _noDeviceLogged;
    // What the virtual keyboard holds. Used with the lock held.
    private readonly HashSet<ushort> _heldKeys = [];
    private InputEvent _lastPosition = InputEvent.Position(ushort.MaxValue / 2, ushort.MaxValue / 2);
    private volatile bool _disposed;

    /// <param name="reason">Reason to report until the service has answered.</param>
    public HelperInput(HelperClient client, UnavailableReason reason, LogService log)
    {
        _client = client;
        _log = log;
        _reason = _reported = reason;
        _watcher = new Thread(Watch) { IsBackground = true, Name = "input helper watcher" };
        _watcher.Start();
    }

    private UnavailableReason Reason => _eventLost ? UnavailableReason.HelperMissing : _reason;

    public CapabilityStatus Status => Reason is var reason and not UnavailableReason.None
        ? CapabilityStatus.Unavailable(reason)
        : CapabilityStatus.Available;

    /// <summary>Raised after <see cref="Status"/> changed, always on the same thread of its own.</summary>
    public event Action? StatusChanged;

    /// <summary>Returns once the event has reached the system, within the reply timeout.</summary>
    /// <exception cref="DisplayUnavailableException">Input is unavailable, or has just become so.</exception>
    /// <exception cref="InvalidOperationException">The key would complete a reserved combination.</exception>
    public void Send(InputEvent input) => Send(() => [input]);

    /// <summary>Moves the pointer as little as the system notices, which wakes a sleeping monitor.</summary>
    public void Wake() => Send(() => [_lastPosition]);

    /// <summary>
    /// Presses and releases a key that does nothing by itself. Does nothing while the viewer holds a
    /// key: that has the same effect already, and together they could be a shortcut.
    /// </summary>
    public void Tap(ushort key) => Send(() =>
        _heldKeys.Count > 0 ? [] : [InputEvent.Key(key, pressed: true), InputEvent.Key(key, pressed: false)]);

    private void Send(Func<InputEvent[]> choose)
    {
        RequireAvailable();
        long started = Stopwatch.GetTimestamp();
        if (!Monitor.TryEnter(_sync, ReplyTimeout))
        {
            _eventLost = true;
            _changed.Set();
            throw Unavailable(UnavailableReason.HelperMissing);
        }
        try
        {
            DropAfterLostEvent();
            // Whoever held the lock may have found out that the service is gone.
            RequireAvailable();
            var events = choose();
            var left = ReplyTimeout - Stopwatch.GetElapsedTime(started);
            var answer = Ask(left > TimeSpan.Zero ? left : TimeSpan.Zero, events);
            foreach (var input in events) Remember(input, answer);
            if (answer == ReplyStatus.ReservedKeys)
                throw new InvalidOperationException("This key combination is reserved for the device itself.");
            if (answer != ReplyStatus.Ok)
            {
                _changed.Set();
                RequireAvailable();
            }
        }
        finally
        {
            Monitor.Exit(_sync);
        }
    }

    /// <summary>Call with the lock held.</summary>
    private void Remember(InputEvent input, ReplyStatus? answer)
    {
        if (input.Kind == InputEventKind.Position) _lastPosition = input;
        if (input.Kind != InputEventKind.Key || answer != ReplyStatus.Ok) return;
        if (input.Value != 0) _heldKeys.Add(input.Code);
        else _heldKeys.Remove(input.Code);
    }

    /// <exception cref="DisplayUnavailableException">Input is unavailable.</exception>
    public void RequireAvailable()
    {
        if (Reason is var reason and not UnavailableReason.None) throw Unavailable(reason);
    }

    /// <summary>Call with the lock held, before asking anything.</summary>
    private void DropAfterLostEvent()
    {
        if (!_eventLost) return;
        _client.Disconnect();
        _devicesSinceMs = null;
        _heldKeys.Clear();
        _reason = UnavailableReason.HelperMissing; // before the flag, so that the status never flickers
        _eventLost = false;
    }

    private static DisplayUnavailableException Unavailable(UnavailableReason reason) => new(
        reason,
        $"Mouse and keyboard control is unavailable on this device: {CapabilityStatus.Unavailable(reason).WireReason}");

    /// <summary>Asks the service and takes the status from its answer. Call with the lock held.</summary>
    private ReplyStatus? Ask(TimeSpan timeout, params ReadOnlySpan<InputEvent> events)
    {
        var answer = _client.Ask(Messages.InputRequest(events), timeout)?.Status;
        if (answer is ReplyStatus.Ok or ReplyStatus.ReservedKeys)
        {
            long now = Environment.TickCount64;
            _devicesSinceMs ??= now;
            _noDeviceLogged = false;
            if (now - _devicesSinceMs >= SettleMs) _reason = UnavailableReason.None;
            return answer;
        }

        _devicesSinceMs = null;
        _heldKeys.Clear(); // released together with the devices
        if (answer == ReplyStatus.NoInputDevice && !_noDeviceLogged)
        {
            _noDeviceLogged = true;
            _log.Warning("Screen helper: it cannot create a virtual keyboard and mouse; its own log says why");
        }
        _reason = answer switch
        {
            null => UnavailableReason.HelperMissing,
            // Another user is in front of the screen, so there is nothing of this one to control.
            ReplyStatus.OtherUser => UnavailableReason.NoPicture,
            // The screen gets the same answer in the other cases, and logs it.
            _ => UnavailableReason.Error,
        };
        return answer;
    }

    /// <summary>Asks without an event, which creates the devices and keeps them and what they hold.</summary>
    private void Watch()
    {
        while (!_disposed)
        {
            try
            {
                Report();
                lock (_sync)
                {
                    DropAfterLostEvent();
                    if (!_disposed) Ask(ReplyTimeout);
                }
                Report();
            }
            catch (Exception ex)
            {
                _log.Error("Screen helper: watching the input failed", ex);
            }
            _changed.WaitOne(CheckSpacingMs);
        }
    }

    /// <summary>Not under the lock: a listener may wait for a thread that is sending input.</summary>
    private void Report()
    {
        var reason = Reason;
        if (reason == _reported) return;
        _reported = reason;
        _log.Info($"Input: {Status}");
        StatusChanged?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _changed.Set();
        // Every step of the watcher ends within the reply timeout.
        _watcher.Join(TimeSpan.FromSeconds(3));
        lock (_sync)
        {
            _reason = UnavailableReason.HelperMissing;
            _client.Dispose();
        }
        // The event is not disposed: a thread that waited for the lock in vain may still set it.
    }
}
