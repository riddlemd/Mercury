namespace Mercury.Core.Library;

/// <summary>
/// What the Library has read: each recent chat's items, kept with the marker they were read at, so a refresh re-reads only
/// chats that moved (Hermes desktop's <c>store/item-index.ts</c>). Held in memory; safe to read while chats arrive.
/// </summary>
public sealed class LibraryIndex
{
    /// <summary>The recent chats followed per machine (Hermes desktop's <c>MAX_INDEXED_CHATS</c>).</summary>
    public const int MaxChats = 60;

    private sealed record Entry(LibraryChat Chat, IReadOnlyList<LibraryItem> Items);

    private readonly object _lock = new();
    private readonly Dictionary<LibraryChatKey, Entry> _chats = [];
    private IReadOnlyList<LibraryItem>? _merged;
    private long _version;

    /// <summary>Moves whenever the items change, so a view can tell its copy is stale.</summary>
    public long Version { get { lock (_lock) return _version; } }

    public int ChatCount { get { lock (_lock) return _chats.Count; } }

    /// <summary>The most recent chats of what a machine listed: each chat once, newest first, at most <see cref="MaxChats"/>.</summary>
    public static IReadOnlyList<LibraryChat> Window(IEnumerable<LibraryChat> listed) =>
        [.. listed.OrderByDescending(c => c.LastActive).DistinctBy(c => c.Key).Take(MaxChats)];

    /// <summary>The chats not read yet or whose marker moved since.</summary>
    public IReadOnlyList<LibraryChat> NeedReading(IEnumerable<LibraryChat> window)
    {
        lock (_lock) return [.. window.Where(c => !_chats.TryGetValue(c.Key, out var held) || held.Chat.Marker != c.Marker)];
    }

    /// <summary>Forgets a machine's chats that left its window (deleted, archived, aged out), except agents that failed to list.</summary>
    /// <returns>Whether anything was forgotten.</returns>
    public bool Retain(string machine, IReadOnlyCollection<LibraryChat> window, IReadOnlySet<string> keepProfiles)
    {
        var listed = window.Select(c => c.Key).ToHashSet();
        lock (_lock)
        {
            var gone = _chats.Keys.Where(k => k.Machine == machine && !listed.Contains(k) && !keepProfiles.Contains(k.Profile)).ToList();
            foreach (var key in gone) _chats.Remove(key);
            if (gone.Count > 0) Changed();
            return gone.Count > 0;
        }
    }

    public void Set(LibraryChat chat, ChatItems.ChatItemsSnapshot snapshot)
    {
        var items = LibraryItems.From(chat, snapshot);
        lock (_lock)
        {
            _chats[chat.Key] = new Entry(chat, items);
            Changed();
        }
    }

    /// <summary>Every item of every chat, newest first; equal times put the more recently active chat first.</summary>
    public IReadOnlyList<LibraryItem> Items()
    {
        lock (_lock)
            return _merged ??= [.. _chats.Values.OrderByDescending(e => e.Chat.LastActive).SelectMany(e => e.Items).OrderByDescending(i => i.Time)];
    }

    private void Changed()
    {
        _version++;
        _merged = null;
    }
}
