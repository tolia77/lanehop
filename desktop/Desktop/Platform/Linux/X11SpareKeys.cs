using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Services;
using Desktop.Services.Display;

namespace Desktop.Platform.Linux;

/// <summary>What typing into an X11 application needs from the X server.</summary>
internal interface IX11Keyboard : IDisposable
{
    /// <summary>On a Wayland desktop: whether the active window belongs to an X11 application.</summary>
    bool ApplicationIsInFront();

    /// <summary>The keycodes without a meaning, highest first.</summary>
    IReadOnlyList<int> FindEmptyKeys();

    /// <summary>Gives each key the keysym at the same place; 0 takes its meaning away.</summary>
    void Assign(IReadOnlyList<int> keys, IReadOnlyList<uint> keysyms);
}

/// <summary>
/// Gives characters to unused keys while an X11 application is in front on a Wayland desktop. KWin
/// types a character that the layout lacks by changing the keymap for a moment, and such an
/// application asks for the keymap only when it is the old one again.
/// </summary>
/// <param name="connect">
/// Opens a connection, or returns null without an X server. Called for every step: Xwayland can stop
/// and start again, and Xlib ends the process when a connection that is in use breaks.
/// </param>
internal sealed class X11SpareKeys(Func<IX11Keyboard?> connect)
{
    /// <summary>How many characters get a key at a time.</summary>
    public const int MaxKeys = 8;

    /// <summary>An application asks for a key's meaning only when it handles the key.</summary>
    public const int SettleMs = 50;

    private const int AnswerTimeoutMs = 2000;

    /// <summary>Nobody needs the result, and a slower server finishes the step later.</summary>
    private const int ClearTimeoutMs = 500;

    /// <summary>KWin changes this one itself while it types.</summary>
    private const int KeyOfDesktop = 202;

    // Taken while a step runs, so that a frozen server blocks one thread and not one per command.
    private readonly SemaphoreSlim _free = new(1);
    // The keys that this text uses, or null before it has used any.
    private int[]? _keys;

    /// <summary>
    /// The keycodes for the first characters, as many as there are keys, or null when no X11
    /// application is in front. The keys are in use until <see cref="Clear"/>.
    /// </summary>
    /// <exception cref="DisplayUnavailableException">There is no spare key, or the X server does not answer.</exception>
    public IReadOnlyList<int>? Assign(IReadOnlyList<uint> keysyms)
    {
        var keys = _keys;
        int[]? used = null;
        try
        {
            Run(AnswerTimeoutMs,
                keyboard =>
                {
                    if (!keyboard.ApplicationIsInFront()) return;
                    keys ??= keyboard.FindEmptyKeys().Where(key => key != KeyOfDesktop).Take(MaxKeys).ToArray();
                    var chosen = keys[..Math.Min(keys.Length, keysyms.Count)];
                    keyboard.Assign(chosen, [.. keysyms.Take(chosen.Length)]);
                    used = chosen;
                },
                undo: keyboard => Clear(keyboard, keys));
        }
        catch
        {
            _keys = null; // the step has cleared them, or will
            throw;
        }
        if (used is { Length: 0 })
            throw new DisplayUnavailableException(
                UnavailableReason.Error, "Text cannot be typed because the device's keyboard layout has no unused key.");
        _keys = keys;
        return used;
    }

    /// <summary>Takes the characters away from the keys after the application had time for the last ones. Never fails.</summary>
    public void Clear()
    {
        if (_keys is not { } keys) return;
        _keys = null;
        Thread.Sleep(SettleMs);
        try
        {
            Run(ClearTimeoutMs, keyboard => Clear(keyboard, keys), undo: _ => { });
        }
        catch (DisplayUnavailableException)
        {
            // What happened to the text is what counts for the sender.
        }
    }

    private static void Clear(IX11Keyboard keyboard, int[]? keys)
    {
        if (keys != null) keyboard.Assign(keys, new uint[keys.Length]);
    }

    /// <summary>
    /// Runs the step on a thread of its own, because Xlib waits for a frozen server without a limit.
    /// A step that fails, or ends after its time is up, is undone.
    /// </summary>
    private void Run(int timeoutMs, Action<IX11Keyboard> step, Action<IX11Keyboard> undo)
    {
        const int Running = 0, Done = 1, GivenUp = 2;
        int state = Running;
        bool failed = false;
        long started = Stopwatch.GetTimestamp();
        if (!_free.Wait(timeoutMs)) throw NotAnswering();

        var task = Task.Factory.StartNew(() =>
        {
            try
            {
                using var keyboard = connect();
                if (keyboard == null) return;
                bool counts = false;
                try
                {
                    step(keyboard);
                    counts = Interlocked.CompareExchange(ref state, Done, Running) == Running;
                }
                finally
                {
                    if (!counts) undo(keyboard);
                }
            }
            catch (Exception)
            {
                failed = true;
            }
            finally
            {
                _free.Release();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        int leftMs = Math.Max(0, timeoutMs - (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        bool inTime = task.Wait(leftMs) || Interlocked.CompareExchange(ref state, GivenUp, Running) == Done;
        if (!inTime || (failed && Volatile.Read(ref state) != Done)) throw NotAnswering();
    }

    private static DisplayUnavailableException NotAnswering() => new(
        UnavailableReason.Error, "The device's X server does not answer, so the text was not typed completely.");
}
