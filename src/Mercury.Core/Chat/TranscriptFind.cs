using System.Runtime.CompilerServices;

namespace Mercury.Core.Chat;

/// <summary>What a search needs shown: how far back the transcript must be rendered and which folded parts to open.</summary>
/// <param name="OldestMessage">Index (into the full list) of the oldest message holding a match, or -1.</param>
/// <param name="Messages">How many messages hold a match.</param>
/// <param name="Hits">Their indices, oldest first.</param>
/// <param name="Groups">Tool steps with a match anywhere: the step group holding them opens.</param>
/// <param name="Details">Tool steps whose match sits in the folded detail (command, fields, output, diff): the card opens.</param>
public sealed record FindPlan(int OldestMessage, int Messages, IReadOnlyList<int> Hits, IReadOnlySet<ChatPart> Groups, IReadOnlySet<ChatPart> Details)
{
    public static readonly FindPlan None = new(-1, 0, [], new HashSet<ChatPart>(), new HashSet<ChatPart>());

    /// <summary>Changes whenever a part of <paramref name="message"/> starts or stops being forced open, so a bubble
    /// re-renders only for a search that touches it.</summary>
    public int Signature(ChatMessage message)
    {
        var hash = new HashCode();
        for (var i = 0; i < message.Parts.Count; i++)
        {
            var part = message.Parts[i];
            if (Groups.Contains(part)) hash.Add(i * 2 + 1);
            if (Details.Contains(part)) hash.Add(i * 2 + 2);
        }
        return hash.ToHashCode();
    }
}

/// <summary>
/// Find in chat over the whole transcript, not just what is on screen. Mercury renders the newest messages and folds
/// tool steps, so the page can only count what is already drawn; this says which older messages and folded parts hold a
/// match so the view can draw them first. Matching is case-insensitive over the text a reader sees: messages, thought
/// process, and each step's title, target, command, fields, output and diff.
/// </summary>
public static class TranscriptFind
{
    private static readonly ConditionalWeakTable<ToolPart, ToolText> s_tools = new();

    private sealed record ToolText(int Version, string Head, string Detail);

    public static bool Contains(string? text, string query) =>
        query.Length > 0 && text is not null && text.Contains(query, StringComparison.OrdinalIgnoreCase);

    public static FindPlan Plan(IReadOnlyList<ChatMessage> messages, string query)
    {
        if (string.IsNullOrEmpty(query)) return FindPlan.None;
        var hitMessages = new List<int>();
        var groups = new HashSet<ChatPart>();
        var details = new HashSet<ChatPart>();
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            var hit = false;
            if (message.Role != ChatRole.Assistant || message.Command is not null || message.Notice is not null)
            {
                hit = Contains(message.PlainText, query);
            }
            else
            {
                foreach (var part in message.Parts)
                {
                    switch (part)
                    {
                        case TextPart t when Contains(t.Text, query): hit = true; break;
                        case ReasoningPart r when Contains(r.Text, query): hit = true; break;
                        case ToolPart tool:
                            var text = TextOf(tool);
                            var inHead = Contains(text.Head, query);
                            var inDetail = Contains(text.Detail, query);
                            if (inHead || inDetail) { hit = true; groups.Add(tool); }
                            if (inDetail) details.Add(tool);
                            break;
                    }
                }
            }
            if (!hit) continue;
            hitMessages.Add(i);
        }
        return hitMessages.Count == 0 ? FindPlan.None : new FindPlan(hitMessages[0], hitMessages.Count, hitMessages, groups, details);
    }

    private static ToolText TextOf(ToolPart tool)
    {
        if (s_tools.TryGetValue(tool, out var held) && held.Version == tool.Version) return held;
        var view = ToolViews.For(tool);
        var head = string.Join('\n', new[] { view.Title, view.Target }.Where(s => !string.IsNullOrEmpty(s)));
        var detail = string.Join('\n', new[] { view.Command, view.WorkingDirectory, view.Error, view.Output }
            .Concat(view.Fields.Select(f => f.Value))
            .Concat(view.Diff?.Select(l => l.Text) ?? [])
            .Concat(view.Steps.SelectMany(s => new[] { s.Title, s.Target, s.Command, s.Error, s.Output }))
            .Where(s => !string.IsNullOrEmpty(s)));
        var made = new ToolText(tool.Version, head, detail);
        s_tools.AddOrUpdate(tool, made);
        return made;
    }
}
