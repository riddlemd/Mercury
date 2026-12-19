using System.Globalization;
using System.Text.RegularExpressions;
using Mercury.Core.Chat;

namespace Mercury.Core.ChatItems;

public enum ChatItemsTab { All, Artifacts, Files, Web }

/// <summary>What the panel lists for one chat.</summary>
public sealed record ChatItemsSnapshot(IReadOnlyList<ChatArtifact> Artifacts, IReadOnlyList<ChatItem> Files, IReadOnlyList<ChatItem> Links)
{
    public static ChatItemsSnapshot Empty { get; } = new([], [], []);

    public int Total => Artifacts.Count + Files.Count + Links.Count;

    public int Count(ChatItemsTab tab) => tab switch
    {
        ChatItemsTab.Artifacts => Artifacts.Count,
        ChatItemsTab.Files => Files.Count,
        ChatItemsTab.Web => Links.Count,
        _ => Total,
    };

    /// <summary>Reads a chat's transcript the way Hermes desktop does: assistant text and tool results only.</summary>
    public static ChatItemsSnapshot From(IEnumerable<ChatMessage> messages, DateTimeOffset fallbackTime)
    {
        var rows = new List<ScanRow>();
        var texts = new List<(string, DateTimeOffset)>();
        foreach (var message in messages)
        {
            if (message.Role != ChatRole.Assistant || message.Notice is not null || message.Command is not null) continue;
            var time = message.Timestamp ?? fallbackTime;
            foreach (var part in message.Parts)
            {
                switch (part)
                {
                    case TextPart { Text.Length: > 0 } text:
                        rows.Add(new(ScanRole.Assistant, null, text.Text, message.Timestamp));
                        texts.Add((text.Text, time));
                        break;
                    case ToolPart tool when !string.IsNullOrEmpty(tool.Result):
                        rows.Add(new(ScanRole.Tool, tool.Name, tool.Result, message.Timestamp));
                        break;
                }
            }
        }
        var items = ChatItemScanner.Collect(rows, fallbackTime);
        return new(ChatItemArtifacts.Collect(texts), [.. items.Where(i => i.Kind != ChatItemKind.Link)], [.. items.Where(i => i.Kind == ChatItemKind.Link)]);
    }
}

/// <summary>One section of the list: what it is called, how many it holds, how many rows show, and whether "See all" is offered.</summary>
public sealed record ChatItemsSection(ChatItemsTab Tab, string Label, int Count, int Shown, bool SeeAll);

/// <summary>Which sections a tab shows (<c>chat-items-pane.tsx</c> <c>ItemSections</c>): All shows each non-empty section's first rows, a kind's tab shows its whole list.</summary>
public static class ChatItemsPlan
{
    /// <summary>Rows a section of All shows before "See all".</summary>
    public const int SectionRows = 3;

    public static IReadOnlyList<ChatItemsSection> Sections(ChatItemsSnapshot snapshot, ChatItemsTab tab)
    {
        var all = tab == ChatItemsTab.All;
        return [.. new[] { ChatItemsTab.Artifacts, ChatItemsTab.Files, ChatItemsTab.Web }
            .Where(t => (all || tab == t) && snapshot.Count(t) > 0)
            .Select(t =>
            {
                var count = snapshot.Count(t);
                return new ChatItemsSection(t, ChatItemsCopy.Tab(t), count, all ? Math.Min(count, SectionRows) : count, all && count > SectionRows);
            })];
    }
}

/// <summary>Hermes desktop's English wording for the panel (<c>chat-items-copy.ts</c>).</summary>
public static class ChatItemsCopy
{
    public const string Pane = "Items";
    public const string TabsLabel = "Chat items";
    public const string SeeAllShort = "See all";
    public const string ArtifactsIntro = "Pages, graphics and long code made in this chat. A new version of the same piece stays in one card.";
    public const string AllItems = "All items";
    public const string EmptyTitle = "Nothing here yet";
    public const string EmptyDescription = "Pages, files and links the agent makes or finds in this chat show up here.";
    public const string NoChat = "Open a chat to see what it made.";

    public static string Tab(ChatItemsTab tab) => tab switch
    {
        ChatItemsTab.Artifacts => "Library",
        ChatItemsTab.Files => "Files",
        ChatItemsTab.Web => "Web",
        _ => "All",
    };

    public static string SeeAll(string section) => $"See all {section}";

    public static string Version(int version) => $"v{version}";

    public static string Kind(ChatArtifactKind kind) => kind switch
    {
        ChatArtifactKind.Html => "Interactive page",
        ChatArtifactKind.Svg => "Graphic",
        _ => "Code",
    };
}

/// <summary>The small words on a row: its time, its type tag and a link's host and title (<c>library-collections.tsx</c>, <c>lib/external-link.tsx</c>).</summary>
public static partial class ChatItemLabels
{
    /// <summary>Compact day and clock, no year or seconds ("Dec 19, 3:45 PM").</summary>
    public static string Time(DateTimeOffset time, CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        var local = time.ToLocalTime();
        return $"{local.ToString("MMM d", culture)}, {local.ToString("t", culture)}";
    }

    /// <summary>The short tag a file row wears: its extension, else its kind ("link", "png", "file").</summary>
    public static string TypeTag(ChatItem item)
    {
        if (item.Kind == ChatItemKind.Link) return "link";
        var name = item.Value.Split('?', '#')[0];
        var ext = ExtensionRe().Match(name);
        if (ext.Success) return ext.Groups[1].Value;
        if (item.Value.StartsWith("data:image/", StringComparison.Ordinal))
            return item.Value["data:image/".Length..].Split(';', ',')[0] is { Length: > 0 } sub ? sub : "image";
        return item.Kind == ChatItemKind.Image ? "image" : "file";
    }

    [GeneratedRegex(@"\.([a-z0-9]{1,5})$", RegexOptions.IgnoreCase)] private static partial Regex ExtensionRe();

    private static Uri? Parse(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri
        : Uri.TryCreate("https://" + value, UriKind.Absolute, out var guess) ? guess : null;

    /// <summary>"host/path" of an address, without "www." or a trailing slash.</summary>
    public static string HostPath(string value)
    {
        if (Parse(value) is not { } url) return value;
        var host = Regex.Replace(url.Host, "^www\\.", "");
        var path = url.AbsolutePath is { } p && p != "/" ? p.TrimEnd('/') : "";
        return host + path;
    }

    [GeneratedRegex(@"\.a\d+\..*$", RegexOptions.IgnoreCase)] private static partial Regex ArticleSuffix();
    [GeneratedRegex(@"\.(?:html?|php|aspx?)$", RegexOptions.IgnoreCase)] private static partial Regex PageExtension();
    [GeneratedRegex(@"(?:[-_.](?:[a-z]{1,3}\d{2,}|i\d{2,}))+$", RegexOptions.IgnoreCase)] private static partial Regex IdSuffix();
    [GeneratedRegex(@"^(?:[a-z]{1,3}\d+|\d+)$", RegexOptions.IgnoreCase)] private static partial Regex OpaqueId();

    private static string CleanSlug(string segment)
    {
        string decoded;
        try { decoded = Uri.UnescapeDataString(segment); } catch (UriFormatException) { return ""; }
        decoded = IdSuffix().Replace(PageExtension().Replace(ArticleSuffix().Replace(decoded, ""), ""), "");
        return Regex.Replace(Regex.Replace(decoded, "[_-]+", " "), @"\s+", " ").Trim();
    }

    /// <summary>A readable title for an address from its last meaningful path segment ("some-guide" → "Some Guide"), else its host and path.</summary>
    public static string SlugTitle(string value)
    {
        if (Parse(value) is { } url)
        {
            foreach (var segment in url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Reverse())
            {
                var cleaned = CleanSlug(segment);
                if (cleaned.Length == 0 || !Regex.IsMatch(cleaned, "[a-z]", RegexOptions.IgnoreCase)) continue;
                if (OpaqueId().IsMatch(cleaned.Replace(" ", ""))) continue;
                // An identifier (a digit, a capital or a dot, no spaces: v1.0.1, README.md) keeps its exact casing.
                var identifier = cleaned.Any(char.IsDigit) || cleaned.Any(char.IsAsciiLetterUpper) || cleaned.Contains('.');
                var label = identifier && !cleaned.Contains(' ') ? cleaned : Regex.Replace(cleaned, @"\b[a-z]", m => m.Value.ToUpperInvariant());
                if (label.Length >= 4) return label;
            }
        }
        return HostPath(value);
    }
}
