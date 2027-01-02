using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mercury.Core.Sessions;

/// <summary>
/// The conversation a messaging chat belongs to, from the sidebar row's <c>origin_json</c> (the gateway's
/// <c>SessionSource.to_dict()</c>): the room or DM, who started it, and whether it is a thread.
/// </summary>
public sealed record ChatOrigin(string? ChatName, string? ChatType, string? UserName, bool InThread)
{
    /// <summary>The origin in <paramref name="json"/>, or null when there is none to show.</summary>
    public static ChatOrigin? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            if (JsonNode.Parse(json) is not JsonObject o) return null;
            var origin = new ChatOrigin(Str(o, "chat_name"), Str(o, "chat_type"), Str(o, "user_name"), Str(o, "thread_id") is not null);
            return origin.ChatName is null && origin.UserName is null ? null : origin;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The room as the line under the title names it: <c>#Agents</c> for a group or channel, the name for
    /// anything else, nothing for a DM (the person already says who it is with).</summary>
    public string? Room => ChatName is null || ChatType == "dm" ? null
        : ChatType is "group" or "channel" ? "#" + ChatName : ChatName;

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>().Trim() is { Length: > 0 } s ? s : null;
}

/// <summary>One collapsible source group under an agent in the chats panel: a messaging platform, Webhooks, a kind of agent run or Cron jobs.</summary>
public sealed record SourceGroup(string Id, string Label, ImmutableArray<SessionRow> Rows)
{
    public DateTimeOffset LastActive => Rows.Length == 0 ? DateTimeOffset.MinValue : Rows.Max(r => r.LastActive);
}

/// <summary>
/// Where chats come from, as Hermes desktop names and fetches them (<c>lib/session-source.ts</c>,
/// <c>app/session/hooks/use-session-list-actions.ts</c>): its recents slice leaves out cron and every messaging
/// platform, which arrive in their own slices; acp, kanban, oneshot, subagent and tool rows it shows nowhere in the
/// chat list. Mercury shows all of those sources: the person's own chats first, then one group per messaging platform,
/// Webhooks (the reference gives webhooks a section of their own), one group per kind of agent run (One-shot, Tool
/// runs, Kanban, Editors, Subagents) and Cron jobs last (the <c>automations</c> group).
///
/// The run groups are a deliberate difference from Hermes desktop: the person wants insight into everything an agent
/// does, and Hermes itself counts cron, webhook, push, kanban, tool and oneshot rows as automated work
/// (<c>hermes_cli/sessions_cmd.py</c> <c>_AUTOMATED_SOURCES</c>). Only the recents slice's exclusions differ from the
/// reference by what the messaging slice is asked for; the recents list itself is unchanged.
/// </summary>
public static class ChatSources
{
    /// <summary>The group holding cron runs.</summary>
    public const string Automations = "automations";

    /// <summary>The group holding webhook-started chats.</summary>
    public const string Webhooks = "webhooks";

    /// <summary>Electron's <c>LOCAL_SESSION_SOURCE_IDS</c>: chats run on the machine itself.</summary>
    public static readonly ImmutableArray<string> LocalIds = ["acp", "cli", "codex", "desktop", "gateway", "kanban", "local", "oneshot", "tui"];

    /// <summary>Electron's <c>MESSAGING_SESSION_SOURCE_IDS</c>: external platforms, each its own sidebar section there.</summary>
    public static readonly ImmutableArray<string> MessagingIds =
    [
        "telegram", "discord", "slack", "teams", "mattermost", "matrix", "signal", "whatsapp", "whatsapp_cloud", "bluebubbles",
        "photon", "homeassistant", "email", "sms", "irc", "line", "simplex", "buzz", "ntfy", "raft", "webhook", "api_server",
        "googlechat", "google_chat", "weixin", "wecom", "qqbot", "yuanbao", "dingtalk", "feishu",
    ];

    private static readonly System.Collections.Frozen.FrozenSet<string> Messaging = System.Collections.Frozen.FrozenSet.ToFrozenSet(MessagingIds, StringComparer.Ordinal);

    /// <summary>What the recents slice leaves out (Electron's <c>sidebarExcludedSources()</c>).</summary>
    public static string RecentsExclude => string.Join(",", ((string[])["acp", "cron", "kanban", "oneshot", "subagent", "tool"]).Concat(MessagingIds));

    /// <summary>What the command palette's content search leaves out: child sessions, which show in their parent chat's subagent
    /// cards. Every other source is listed in the chat list (or a group) and so is searchable.</summary>
    public const string SearchExclude = "subagent";

    /// <summary>The agent-run sources Mercury lists in groups of their own, in the order the groups follow Webhooks.</summary>
    public static readonly ImmutableArray<string> RunIds = ["oneshot", "tool", "kanban", "acp"];

    // Child sessions: Hermes lists them only when the agent's config turns sessions.show_subagents on, and then in recents.
    private const string Subagents = "subagent";

    private static readonly System.Collections.Frozen.FrozenSet<string> Runs = System.Collections.Frozen.FrozenSet.ToFrozenSet([.. RunIds, Subagents], StringComparer.Ordinal);

    /// <summary>What the messaging slice leaves out: Electron's <c>MESSAGING_EXCLUDED_SOURCES</c> without the run sources, which
    /// Mercury lists, so they are not thrown away before they reach it.</summary>
    public static string MessagingExclude => string.Join(",", ((string[])["cron"]).Concat(LocalIds.Where(id => !RunIds.Contains(id))));

    /// <summary>What the messaging slice lists (<c>messaging_sources</c>, <c>hermes_cli/web_routers/profiles.py</c>): the platforms
    /// and the run sources. An older Hermes ignores it and the exclusion above still applies.</summary>
    public static string MessagingSources => string.Join(",", MessagingIds.Concat(RunIds));

    /// <summary>Electron's slice sizes (<c>CRON_SECTION_LIMIT</c>, <c>MESSAGING_SECTION_LIMIT</c>).</summary>
    public const int CronLimit = 50;
    public const int MessagingLimit = 100;

    public static string? Normalize(string? source) => source?.Trim().ToLowerInvariant() is { Length: > 0 } s ? s : null;

    /// <summary>An external messaging platform (Electron's <c>isMessagingSource</c>).</summary>
    public static bool IsMessaging(string? source) => Normalize(source) is { } id && Messaging.Contains(id);

    /// <summary>A chat started by an automation, not a person: a cron run or a webhook delivery.</summary>
    public static bool IsAutomation(string? source) => Normalize(source) is "cron" or "webhook";

    /// <summary>The platform whose conversation a chat belongs to, when anything sent in it goes out there as the
    /// original sender (<c>gateway/session_ingress.py</c> runs every turn under the stored origin); null otherwise.</summary>
    public static string? MessagingPlatform(string? source) => IsMessaging(source) && !IsAutomation(source) ? Normalize(source) : null;

    /// <summary>Work an agent or a schedule started, not a person: cron, webhooks and the run sources. Lists of "recent chats" leave
    /// these out; their groups hold them.</summary>
    public static bool IsAutomated(string? source) => IsAutomation(source) || Normalize(source) is { } id && Runs.Contains(id);

    /// <summary>The group a row goes in under its agent; null for the person's own chats.</summary>
    public static string? GroupOf(string? source) => Normalize(source) switch
    {
        "cron" => Automations,
        "webhook" => Webhooks,
        var id when IsMessaging(id) || id is not null && Runs.Contains(id) => id,
        _ => null,
    };

    /// <summary>A group's name for people: the source's own name except where that reads as jargon in a list of chats.</summary>
    public static string GroupLabel(string? source) => Normalize(source) switch
    {
        "acp" => "Editors",
        "tool" => "Tool runs",
        Subagents => "Subagents",
        _ => Label(source),
    };

    private static readonly Dictionary<string, string> Labels = new()
    {
        // Hermes desktop's own name for the cron section (apps/desktop src/i18n/en.ts cronJobs); the group id stays "automations".
        [Automations] = "Cron jobs",
        ["acp"] = "ACP", ["api_server"] = "API", ["bluebubbles"] = "iMessage", ["buzz"] = "Buzz", ["cli"] = "CLI", ["codex"] = "Codex",
        ["cron"] = "Cron", ["desktop"] = "Desktop", ["dingtalk"] = "DingTalk", ["discord"] = "Discord", ["email"] = "Email", ["feishu"] = "Feishu",
        ["gateway"] = "Gateway", ["google_chat"] = "Google Chat", ["googlechat"] = "Google Chat", ["homeassistant"] = "Home Assistant",
        ["irc"] = "IRC", ["kanban"] = "Kanban", ["line"] = "LINE", ["local"] = "Local", ["matrix"] = "Matrix", ["mattermost"] = "Mattermost",
        ["ntfy"] = "ntfy", ["oneshot"] = "One-shot", ["photon"] = "Photon", ["qqbot"] = "QQ", ["raft"] = "Raft", ["signal"] = "Signal",
        ["simplex"] = "SimpleX Chat", ["slack"] = "Slack", ["sms"] = "SMS", ["teams"] = "Microsoft Teams", ["telegram"] = "Telegram",
        ["tui"] = "TUI", ["webhook"] = "Webhook", ["wecom"] = "WeCom", ["weixin"] = "WeChat", ["whatsapp"] = "WhatsApp",
        ["whatsapp_cloud"] = "WhatsApp", ["yuanbao"] = "Yuanbao",
    };

    /// <summary>A source's name for people (Electron's <c>sessionSourceLabel</c>): known names, else the id in title case.</summary>
    public static string Label(string? source)
    {
        if (Normalize(source) is not { } id) return "";
        if (Labels.TryGetValue(id, out var label)) return label;
        var words = id.Split(['_', '-'], StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', words.Select(w => char.ToUpper(w[0], CultureInfo.InvariantCulture) + w[1..]));
    }

    // Electron's PLATFORM_ICONS colours (app/messaging/platform-icon.tsx). Matrix's mark is black there (monochrome),
    // unreadable on the dark panel, so it takes Matrix's own green; cron and the Cron jobs group take the warning amber.
    private static readonly Dictionary<string, string> Colors = new()
    {
        ["matrix"] = "#0DBD8B", ["cron"] = "#D29922", [Automations] = "#D29922",
        ["telegram"] = "#26A5E4", ["discord"] = "#5865F2", ["slack"] = "#4A154B", ["teams"] = "#6264A7", ["mattermost"] = "#0058CC",
        ["signal"] = "#3A76F0", ["whatsapp"] = "#25D366", ["whatsapp_cloud"] = "#25D366", ["bluebubbles"] = "#0BD318", ["photon"] = "#6366F1",
        ["homeassistant"] = "#18BCF2", ["email"] = "#EA4335", ["sms"] = "#F43F5E", ["irc"] = "#64748B", ["line"] = "#06C755",
        ["simplex"] = "#0EA5E9", ["buzz"] = "#F59E0B", ["ntfy"] = "#317F6F", ["webhook"] = "#71717A", [Webhooks] = "#71717A", ["api_server"] = "#64748B",
        ["googlechat"] = "#00AC47", ["google_chat"] = "#00AC47", ["weixin"] = "#07C160", ["wecom"] = "#07C160", ["qqbot"] = "#EB1923",
        ["yuanbao"] = "#FB7299", ["dingtalk"] = "#0089FF", ["feishu"] = "#3370FF",
    };

    /// <summary>The platform's brand colour for its badge; null draws the badge in the theme's own colours.</summary>
    public static string? Color(string? source) => Normalize(source) is { } id && Colors.TryGetValue(id, out var c) ? c : null;

    /// <summary>The badge's letter: the label's first (cron and webhook get glyphs of their own in the view).</summary>
    public static string Monogram(string? source) => Label(source) is { Length: > 0 } l ? l[..1].ToUpperInvariant() : "?";

    // Webhooks, then each run group in a fixed order (the same place on every agent), then Cron jobs.
    private static int Tier(string id) => id == Automations ? 100 : id == Webhooks ? 1 : Array.IndexOf([.. RunIds, Subagents], id) is var i and >= 0 ? 2 + i : 0;

    /// <summary>The rows in source groups: one per platform (newest activity first), Webhooks, One-shot, Tool runs, Kanban,
    /// Editors, Subagents, then Cron jobs; rows inside a group newest first.</summary>
    public static ImmutableArray<SourceGroup> Groups(IEnumerable<SessionRow> rows)
    {
        var groups = rows
            .Select(r => (Row: r, Group: GroupOf(r.Source)))
            .Where(x => x.Group is not null)
            .GroupBy(x => x.Group!, StringComparer.Ordinal)
            .Select(g => new SourceGroup(g.Key, GroupLabel(g.Key), [.. g.Select(x => x.Row).OrderByDescending(r => r.LastActive)]))
            .ToList();
        return [.. groups.OrderBy(g => Tier(g.Id)).ThenByDescending(g => g.LastActive).ThenBy(g => g.Id, StringComparer.Ordinal)];
    }

    /// <summary>
    /// The people-first line under a messaging chat's title: who started it, the platform and the room
    /// (<c>bot1 · Matrix #Agents</c>); null when the row names no sender.
    /// </summary>
    public static string? PeopleLine(SessionRow row)
    {
        if (MessagingPlatform(row.Source) is not { } platform || row.Origin?.UserName is not { } user) return null;
        var place = row.Origin.Room is { } room ? $"{Label(platform)} {room}" : Label(platform);
        return $"{user} · {place}";
    }
}
