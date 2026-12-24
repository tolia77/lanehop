using System;

namespace Desktop.Models;

/// <summary>
/// Where a request came from: the backend, or one input channel of a viewer. What a source holds down
/// is released when it ends, and the answers go back the same way.
/// </summary>
public sealed class InputSource
{
    private readonly Func<string, bool>? _permits;
    private readonly Action<string>? _answer;
    private volatile bool _ended;

    private InputSource()
    {
    }

    /// <param name="permits">Whether the viewer may run a command now. Must be quick and take no lock.</param>
    /// <param name="answer">Sends an answer back to the viewer. Never throws.</param>
    public InputSource(Func<string, bool> permits, Action<string> answer)
    {
        _permits = permits ?? throw new ArgumentNullException(nameof(permits));
        _answer = answer ?? throw new ArgumentNullException(nameof(answer));
    }

    /// <summary>Everything the backend passes on, for all viewers. It has checked their permissions.</summary>
    public static InputSource Relayed { get; } = new();

    public bool IsDirect => _permits is not null;

    /// <summary>Whether a command may run now: the source has not ended and the viewer may do this.</summary>
    public bool Allows(string command) => _permits is null || (!_ended && _permits(command));

    /// <summary>From now on nothing from this source runs, also what already waits.</summary>
    public void End()
    {
        if (IsDirect) _ended = true;
    }

    public void Answer(string json)
    {
        if (!_ended) _answer?.Invoke(json);
    }
}

/// <summary>Input that its viewer may not send, or no longer.</summary>
public sealed class InputRefusedException() : Exception("Not permitted");
