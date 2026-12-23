using System.Globalization;
using System.Text.Json.Nodes;

namespace Mercury.Core.Groups.Board;

/// <summary>An account on the board as a card or the project lists it.</summary>
public sealed record BoardAssignee(long Id, string Username, string? Name);

/// <summary>A label on a card: its name and colour (<c>#rrggbb</c>, lower case; null when the board has none usable).</summary>
public sealed record BoardLabel(long Id, string Title, string? Color)
{
    /// <summary>The label from the board's JSON; Vikunja sends the colour without its <c>#</c>.</summary>
    public static BoardLabel? From(JsonObject label) =>
        label["title"]?.ToString()?.Trim() is { Length: > 0 } title ? new(BoardCard.Number(label["id"]), title, Hex(label["hex_color"]?.ToString())) : null;

    private static string? Hex(string? raw) =>
        raw?.Trim().TrimStart('#') is { Length: 6 } h && h.All(Uri.IsHexDigit) ? "#" + h.ToLowerInvariant() : null;

    /// <summary>The text colour that reads best on the label: black or white, whichever has the higher WCAG contrast.</summary>
    public string? Ink
    {
        get
        {
            if (Color is null) return null;
            static double Channel(string hex, int at)
            {
                var c = int.Parse(hex.AsSpan(at, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
                return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            }
            var lum = 0.2126 * Channel(Color, 1) + 0.7152 * Channel(Color, 3) + 0.0722 * Channel(Color, 5);
            return (lum + 0.05) / 0.05 >= 1.05 / (lum + 0.05) ? "#000000" : "#ffffff";
        }
    }
}

/// <summary>One card of the kanban, as the board's kanban view holds it.</summary>
public sealed record BoardCard(long Id, string Identifier, string Title, string Description, long ColumnId, IReadOnlyList<BoardAssignee> Assignees,
    int Comments, bool Done, DateTimeOffset? DoneAt, DateTimeOffset? Updated)
{
    /// <summary>The card's labels in the board's order (Vikunja sends <c>null</c> for none).</summary>
    public IReadOnlyList<BoardLabel> Labels { get; init; } = [];

    /// <summary>The card from the board's task JSON; a zero date (<c>0001-01-01</c>) means "never".</summary>
    public static BoardCard From(JsonObject task, long columnId) => new(
        Number(task["id"]), task["identifier"]?.ToString() is { Length: > 0 } ident ? ident : $"#{Number(task["id"])}",
        task["title"]?.ToString() ?? "", task["description"]?.ToString() ?? "", columnId,
        [.. (task["assignees"] as JsonArray ?? []).OfType<JsonObject>().Select(Assignee)],
        (int)Number(task["comment_count"]), task["done"] is JsonValue d && d.TryGetValue<bool>(out var done) && done,
        Date(task["done_at"]), Date(task["updated"]))
    {
        Labels = [.. (task["labels"] as JsonArray ?? []).OfType<JsonObject>().Select(BoardLabel.From).OfType<BoardLabel>()],
    };

    public static BoardAssignee Assignee(JsonObject user) =>
        new(Number(user["id"]), user["username"]?.ToString() ?? "", user["name"]?.ToString() is { Length: > 0 } name ? name : null);

    internal static long Number(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<long>(out var n) ? n : node is JsonValue s && long.TryParse(s.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;

    internal static DateTimeOffset? Date(JsonNode? node) =>
        DateTimeOffset.TryParse(node?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) && at.Year > 1 ? at : null;
}

/// <summary>One comment on a card.</summary>
public sealed record BoardComment(long Id, BoardAssignee Author, string Html, DateTimeOffset? Created);

/// <summary>A kanban column (a Vikunja bucket) with its cards in the board's own order.</summary>
public sealed record BoardColumn(long Id, string Title, IReadOnlyList<BoardCard> Cards, bool IsDone)
{
    public const string BacklogTitle = "backlog";
    public const string ReviewTitle = "review";

    public bool IsBacklog => Title.Trim().Equals(BacklogTitle, StringComparison.OrdinalIgnoreCase);

    public bool IsReview => Title.Trim().Equals(ReviewTitle, StringComparison.OrdinalIgnoreCase);
}

/// <summary>What the board's kanban view holds right now: its columns in order, and the ids a write needs.</summary>
public sealed record BoardSnapshot(string Url, string Project, long ViewId, long DefaultColumnId, long DoneColumnId, IReadOnlyList<BoardColumn> Columns, IReadOnlyList<BoardAssignee> People)
{
    /// <summary>The project's page on the board.</summary>
    public string ProjectUrl => $"{Url}/projects/{Project}";

    /// <summary>A card's page on the board.</summary>
    public string CardUrl(long id) => $"{Url}/tasks/{id}";

    public BoardCard? Find(long id) => Columns.SelectMany(c => c.Cards).FirstOrDefault(c => c.Id == id);

    /// <summary>The board with a card shown in another column (at its end), as a drag shows it before the board has answered.</summary>
    public BoardSnapshot Moved(long cardId, long columnId) => Find(cardId) is not { } card || Columns.All(c => c.Id != columnId) ? this : this with
    {
        Columns =
        [
            .. Columns.Select(c => c.Id == columnId ? c with { Cards = [.. c.Cards.Where(k => k.Id != cardId), card with { ColumnId = columnId, Done = c.IsDone }] }
                : c with { Cards = [.. c.Cards.Where(k => k.Id != cardId)] }),
        ],
    };

    /// <summary>The board account's id: from the people the project is shared with, else from any card's assignee.</summary>
    public long? IdOf(string username) =>
        People.Concat(Columns.SelectMany(c => c.Cards).SelectMany(c => c.Assignees)).FirstOrDefault(a => a.Username.Equals(username, StringComparison.OrdinalIgnoreCase))?.Id;
}

/// <summary>Why a board call failed, so the page can word it for a person.</summary>
public enum BoardProblem { Rejected, Forbidden, NotFound, Unreachable, Unreadable, Setup }

/// <summary>A board failure in plain words: never carries a token, a stack trace or the board's raw answer.</summary>
public sealed class BoardException(BoardProblem problem, string message) : Exception(message)
{
    public BoardProblem Problem => problem;
}
