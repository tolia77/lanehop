using System;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Services.Video;

namespace Desktop.Platform.Linux.Sharing;

/// <summary>The desktop environment's own screen sharing, which asks the person at the device.</summary>
internal interface ISharingPortal
{
    /// <summary>What is missing for sharing on this device, or null when nothing is. Opens no dialog.</summary>
    Task<string?> FindProblemAsync();

    /// <summary>
    /// Whether the screen is locked now on a desktop that ends all sharing then, and allows it again
    /// after unlocking. False when the desktop does not say.
    /// </summary>
    Task<bool> EndsWhileLockedAsync();

    /// <summary>
    /// Starts sharing. Opens a dialog unless the permission is enough, and then waits for the answer
    /// without a limit. Every other step has one.
    /// </summary>
    /// <param name="token">The stored permission, or null to ask.</param>
    /// <param name="cancel">Closes the dialog as well.</param>
    Task<SharingAnswer> OpenAsync(string? token, CancellationToken cancel);
}

/// <param name="Desktop">Null unless sharing was allowed and has started.</param>
/// <param name="Token">Permission to store for the next time; null when the desktop gives none.</param>
/// <param name="Refused">The person said no, rather than the question ending in another way.</param>
/// <param name="ControlAllowed">Whether mouse and keyboard were allowed as well.</param>
/// <param name="Problem">Why sharing did not start although it was allowed; otherwise null.</param>
internal sealed record SharingAnswer(
    ISharedDesktop? Desktop, string? Token = null, bool Refused = false, bool ControlAllowed = false,
    string? Problem = null)
{
    public bool Allowed => Desktop != null || Problem != null;
}

/// <summary>Sharing that is open. Disposing it ends it.</summary>
internal interface ISharedDesktop : IAsyncDisposable
{
    /// <summary>Whether the person allowed mouse and keyboard as well.</summary>
    bool ControlAllowed { get; }

    /// <summary>
    /// The desktop ended it, because the person at the device wanted that or because the screen was
    /// locked, see <see cref="ISharingPortal.EndsWhileLockedAsync"/>.
    /// </summary>
    bool Ended { get; }

    /// <summary>It no longer works, and nobody said why.</summary>
    bool Failed { get; }

    /// <summary>
    /// Size of the shared monitor in the unit of <see cref="Move"/>; null when it is not known, or when
    /// that unit is a pixel of the picture.
    /// </summary>
    PictureSize? Size { get; }

    IPictureStream Pictures { get; }

    // Each returns once the desktop has taken the event, or throws DisplayUnavailableException soon.

    /// <param name="code">The kernel's number of the key.</param>
    void Key(ushort code, bool pressed);

    /// <param name="code">The kernel's number of the button.</param>
    void Button(ushort code, bool pressed);

    /// <param name="clicks">Positive is up, away from the user.</param>
    void Wheel(int clicks);

    /// <summary>Moves the pointer to a place on the shared monitor.</summary>
    void Move(double x, double y);
}

/// <summary>Pictures of the shared monitor. They only arrive when something on it changed.</summary>
internal interface IPictureStream : IDisposable
{
    bool Failed { get; }

    /// <summary>Size of the pictures; null before it is known.</summary>
    PictureSize? Size { get; }

    /// <summary>Whether any picture has arrived yet.</summary>
    bool HasStarted { get; }

    /// <summary>The newest picture that was not taken yet, or null when there is none.</summary>
    /// <param name="recycled">Belongs to the stream afterwards, but only if a picture is returned.</param>
    ScreenFrame? Take(ScreenFrame? recycled);
}
