using Mercury.Core.ChatItems;

namespace Mercury.Core.Library;

public static class LibraryItems
{
    /// <summary>Most items one chat keeps (Hermes desktop's <c>MAX_ITEMS_PER_CHAT</c>), newest first.</summary>
    public const int MaxPerChat = 400;

    /// <summary>A chat's snapshot as Library rows: one row per identity and kind (the newest sighting), newest first, capped.</summary>
    public static IReadOnlyList<LibraryItem> From(LibraryChat chat, ChatItemsSnapshot snapshot)
    {
        var rows = snapshot.Artifacts.Select(a => new LibraryItem(chat.Key, chat.Title, LibraryKind.Artifact, a.Id, a.Title, a.Id, a.Time, a, null))
            .Concat(snapshot.Files.Select(f => new LibraryItem(chat.Key, chat.Title, LibraryKind.File, f.Id, f.Label, f.Value, f.Time, null, f)))
            .Concat(snapshot.Links.Select(l => new LibraryItem(chat.Key, chat.Title, LibraryKind.Link, l.Id, ChatItemLabels.SlugTitle(l.Value), l.Value, l.Time, null, l)));
        return [.. rows.OrderByDescending(i => i.Time).DistinctBy(i => (i.Kind, i.Id)).Take(MaxPerChat)];
    }
}
