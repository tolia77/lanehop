using HelperProtocol;

namespace ScreenHelper;

/// <summary>
/// Which keys are down, over all connections: the system sees their virtual keyboards as one, so a
/// reserved combination must not be put together from two of them.
/// </summary>
internal sealed class HeldKeys
{
    private readonly object _sync = new();
    private readonly HashSet<(object Owner, ushort Key)> _held = [];

    /// <summary>False when the key would complete a reserved combination; it then does not count as held.</summary>
    /// <param name="press">Presses the key. Not called for a key that the owner holds already.</param>
    public bool TryPress(object owner, ushort key, Action press)
    {
        lock (_sync)
        {
            if (_held.Contains((owner, key))) return true;
            if (ReservedKeys.Contains(_held.Select(h => h.Key).Append(key).ToHashSet())) return false;
            _held.Add((owner, key));
            press();
            return true;
        }
    }

    /// <param name="release">Releases the key. Not called for a key that the owner does not hold.</param>
    public void Release(object owner, ushort key, Action release)
    {
        lock (_sync)
        {
            if (!_held.Contains((owner, key))) return;
            release();
            _held.Remove((owner, key));
        }
    }

    /// <summary>Forgets an owner whose keyboard is gone.</summary>
    /// <param name="remove">Releases the keys it still holds and removes the keyboard.</param>
    public void Remove(object owner, Action<IReadOnlyList<ushort>> remove)
    {
        lock (_sync)
        {
            try { remove(_held.Where(h => h.Owner == owner).Select(h => h.Key).ToList()); }
            finally { _held.RemoveWhere(h => h.Owner == owner); }
        }
    }
}
