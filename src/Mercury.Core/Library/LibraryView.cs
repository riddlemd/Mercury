using Mercury.Core.ChatItems;

namespace Mercury.Core.Library;

/// <summary>The Library as the page shows it: the items matching the search and agent, counted and listed per tab.</summary>
public sealed class LibraryView
{
    private readonly IReadOnlyList<LibraryItem> _matching;

    private LibraryView(IReadOnlyList<LibraryItem> matching) => _matching = matching;

    /// <summary>Every word of <paramref name="query"/> must appear in an item's title, path or address, or its chat's title.</summary>
    public static LibraryView Of(IReadOnlyList<LibraryItem> items, string? query, LibraryAgentKey? agent)
    {
        var words = (query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return new([.. items.Where(i =>
            (agent is not { } a || (i.Chat.Machine == a.Machine && i.Chat.Profile == a.Profile)) &&
            words.All(w => Has(i.Title, w) || Has(i.Value, w) || Has(i.ChatTitle, w)))]);
    }

    private static bool Has(string text, string word) => text.Contains(word, StringComparison.OrdinalIgnoreCase);

    public int Count(ChatItemsTab tab) => tab == ChatItemsTab.All ? _matching.Count : _matching.Count(i => i.Tab == tab);

    public IReadOnlyList<LibraryItem> Rows(ChatItemsTab tab) => tab == ChatItemsTab.All ? _matching : [.. _matching.Where(i => i.Tab == tab)];
}
