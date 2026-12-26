using Desktop.Services;
using Desktop.Services.Display;

namespace Desktop.Platform.Linux.Helper;

/// <summary>
/// Keeps the viewer's input away from the helper, although the helper would take it: the desktop's own
/// sharing is used instead, or a person allowed only the picture there. Releases need no gate.
/// </summary>
internal sealed class InputGate
{
    private volatile bool _isClosed;

    public bool IsClosed
    {
        get => _isClosed;
        set => _isClosed = value;
    }

    /// <exception cref="DisplayUnavailableException">Input must not go to the helper.</exception>
    public void Require()
    {
        if (_isClosed)
            throw new DisplayUnavailableException(
                UnavailableReason.PermissionRequired, "Mouse and keyboard control was not allowed on this device.");
    }
}
