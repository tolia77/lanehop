using System;
using System.Linq;
using Desktop.Services.Permissions;

namespace Desktop.Host;

/// <summary>
/// What the host lets a viewer do, chosen at the start and fixed for the life of the process. It
/// applies on top of the viewer's own permissions, for the owner too.
/// </summary>
public sealed class HostMode
{
    private readonly string _name;
    private readonly string[]? _allowedCommands;
    private readonly Func<PeerPermissions, PeerPermissions> _limit;

    private HostMode(string name, string[]? allowedCommands, Func<PeerPermissions, PeerPermissions> limit)
    {
        _name = name;
        _allowedCommands = allowedCommands;
        _limit = limit;
    }

    /// <summary>Somebody is signed in to the device: everything is offered.</summary>
    public static HostMode UserSession { get; } = new("user session", null, permissions => permissions);

    /// <summary>
    /// Nobody is signed in to the device yet, so only its screen, mouse and keyboard are offered:
    /// anything more would bypass its login. Both lists name what is allowed, so a command group or
    /// permission added later stays refused until it is listed here. A command added to a group
    /// that is listed is allowed at once.
    /// </summary>
    public static HostMode LoginScreen { get; } = new(
        "login screen",
        ["mouse.", "keyboard.", "webrtc.", "permissions.update"],
        permissions => PeerPermissions.None with
        {
            SeeScreen = permissions.SeeScreen,
            AccessMouse = permissions.AccessMouse,
            AccessKeyboard = permissions.AccessKeyboard,
            ViewerId = permissions.ViewerId,
            ExpiresIn = permissions.ExpiresIn,
        });

    public bool AllowsClipboard => Limit(PeerPermissions.OwnerEquivalent).AccessClipboard;

    public bool AllowsFiles => Limit(PeerPermissions.OwnerEquivalent) is { FilesRead: true } or { FilesWrite: true };

    /// <summary>Whether a command may run. An entry that ends with a dot allows the whole group.</summary>
    public bool Allows(string command) => _allowedCommands is null || _allowedCommands.Any(allowed =>
        allowed.EndsWith('.') ? command.StartsWith(allowed, StringComparison.Ordinal) : command == allowed);

    /// <summary>The permissions that are left of the viewer's own.</summary>
    public PeerPermissions Limit(PeerPermissions permissions) => _limit(permissions);

    public override string ToString() => _name;
}
