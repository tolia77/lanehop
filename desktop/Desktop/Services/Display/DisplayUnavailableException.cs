using System;

namespace Desktop.Services.Display;

/// <summary>
/// A display part could not be opened, or was used while unavailable. An expected condition:
/// callers report <see cref="Reason"/> rather than logging a stack trace.
/// </summary>
public sealed class DisplayUnavailableException : InvalidOperationException
{
    public DisplayUnavailableException(DisplayUnavailableReason reason, string message) : base(message)
    {
        Reason = reason;
    }

    public DisplayUnavailableReason Reason { get; }
}
