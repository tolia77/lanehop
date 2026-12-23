using System;

namespace Desktop.Services.Interfaces;

/// <summary>
/// Keeps one copy of the app per signed-in user: two copies are the same device, and both would
/// answer every request.
/// </summary>
public interface ISingleInstance : IDisposable
{
    /// <summary>
    /// True when this is the only copy; it then stays claimed until disposed or the process ends.
    /// Also true when that cannot be found out, so a broken system does not lock the user out.
    /// Never throws.
    /// </summary>
    bool TryClaim();

    /// <summary>
    /// Asks the copy that holds the claim to show its window. Returns without waiting for it to do
    /// so. Never throws.
    /// </summary>
    void ActivateRunningCopy();

    /// <summary>
    /// Calls back, on any thread, each time another copy asks for the window. A request made after
    /// the claim and before this call is not lost.
    /// </summary>
    void OnActivationRequested(Action callback);
}
