using HelperProtocol;

namespace ScreenHelper;

/// <summary>Reads the first graphics card that is showing something.</summary>
internal sealed class CardPictureSource(Action<string> log) : IPictureSource
{
    private const string Devices = "/dev/dri";
    private static readonly TimeSpan SearchSpacing = TimeSpan.FromSeconds(2);

    private readonly Dictionary<string, DisplayCard> _cards = [];
    // Those that the last search could not open, such as "card1".
    private readonly HashSet<string> _refused = [];
    private DateTime _searchedAt = DateTime.MinValue;
    private string? _lastProblem;

    public (ReplyStatus Status, Picture? Picture) Read()
    {
        try
        {
            Picture? picture;
            try
            {
                picture = ReadCards();
                if (picture == null && Search()) picture = ReadCards();
            }
            catch (IOException) when (Search())
            {
                picture = ReadCards();
            }
            if (picture == null) return (WithoutPicture(_cards.Count, _refused), null);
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

    /// <summary>
    /// The answer when no card has a picture. Usually the monitors are blanked, but one may be on at a
    /// card that cannot be opened.
    /// </summary>
    internal static ReplyStatus WithoutPicture(
        int openCards, IReadOnlySet<string> refused, string connectors = "/sys/class/drm") =>
        openCards > 0 && !Monitors.AnySwitchedOn(refused, connectors) ? ReplyStatus.NoPicture : ReplyStatus.Unreadable;

    public void Dispose()
    {
        foreach (var card in _cards.Values) card.Dispose();
        _cards.Clear();
    }

    private Picture? ReadCards()
    {
        int monitors = Monitors.Count();
        return FirstPicture(RemoveGone().Select(card => (Func<Picture?>)(() => card.Read(monitors))));
    }

    /// <summary>A card that cannot be read counts only when no other one has a picture.</summary>
    /// <exception cref="IOException">There is none, and at least one card could not be read.</exception>
    internal static Picture? FirstPicture(IEnumerable<Func<Picture?>> cards)
    {
        IOException? problem = null;
        foreach (var read in cards)
        {
            try
            {
                if (read() is { } picture) return picture;
            }
            catch (IOException ex)
            {
                problem ??= ex;
            }
        }
        return problem == null ? null : throw problem;
    }

    private List<DisplayCard> RemoveGone()
    {
        foreach (var (path, card) in _cards.ToList())
        {
            if (card.IsGone)
            {
                card.Dispose();
                _cards.Remove(path);
            }
        }
        return [.. _cards.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => c.Value)];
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
        _refused.Clear();
        if (!Directory.Exists(Devices)) return false;
        foreach (string path in Directory.GetFiles(Devices, "card*"))
        {
            if (_cards.ContainsKey(path)) continue;
            if (DisplayCard.TryOpen(path) is not { } card)
            {
                _refused.Add(Path.GetFileName(path));
                continue;
            }
            _cards.Add(path, card);
            found = true;
        }
        return found;
    }
}
