using HelperProtocol;

namespace ScreenHelper;

/// <summary>Reads the first graphics card that is showing something.</summary>
internal sealed class CardPictureSource(Action<string> log) : IPictureSource
{
    private const string Devices = "/dev/dri";
    private static readonly TimeSpan SearchSpacing = TimeSpan.FromSeconds(2);

    private readonly Dictionary<string, DisplayCard> _cards = [];
    private DateTime _searchedAt = DateTime.MinValue;
    private string? _lastProblem;

    public (ReplyStatus Status, Picture? Picture) Read()
    {
        try
        {
            var picture = ReadCards();
            if (picture == null && Search()) picture = ReadCards();
            if (picture == null) return (_cards.Count > 0 ? ReplyStatus.NoPicture : ReplyStatus.Unreadable, null);
            _lastProblem = null;
            return (ReplyStatus.Ok, picture);
        }
        catch (Exception ex) when (ex is IOException or DllNotFoundException or EntryPointNotFoundException)
        {
            // Asked many times a second, so the same problem is written once.
            if (ex.Message != _lastProblem) log($"the picture cannot be taken: {ex.Message}");
            _lastProblem = ex.Message;
            return (ReplyStatus.Unreadable, null);
        }
    }

    public void Dispose()
    {
        foreach (var card in _cards.Values) card.Dispose();
        _cards.Clear();
    }

    private Picture? ReadCards()
    {
        int monitors = Monitors.Count();
        foreach (var (path, card) in _cards.OrderBy(c => c.Key, StringComparer.Ordinal).ToList())
        {
            if (card.IsGone)
            {
                card.Dispose();
                _cards.Remove(path);
            }
            else if (card.Read(monitors) is { } picture) return picture;
        }
        return null;
    }

    /// <summary>
    /// Opens cards that appeared since the last time. Not done for every request: opening a card can
    /// make the opener its controller for a moment. Returns true when there is a new one.
    /// </summary>
    private bool Search()
    {
        var now = DateTime.UtcNow;
        if (now - _searchedAt < SearchSpacing && now >= _searchedAt) return false;
        _searchedAt = now;
        bool found = false;
        if (!Directory.Exists(Devices)) return false;
        foreach (string path in Directory.GetFiles(Devices, "card*"))
        {
            if (_cards.ContainsKey(path) || DisplayCard.TryOpen(path) is not { } card) continue;
            _cards.Add(path, card);
            found = true;
        }
        return found;
    }
}
