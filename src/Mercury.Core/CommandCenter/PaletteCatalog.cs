using Mercury.Core.Chat;
using Mercury.Core.Gateway;
using Mercury.Core.Sessions;
using Mercury.Core.Tabs;

namespace Mercury.Core.CommandCenter;

/// <summary>An agent on a machine and the chats its list holds (its own, messaging and automation chats).</summary>
public sealed record PaletteAgent(string Name, string Label, bool IsDefault, IReadOnlyList<SessionRow> Rows)
{
    /// <summary>The agent's colour (its orb in the chats panel).</summary>
    public string? Color { get; init; }

    public string? Glyph { get; init; }
}

/// <summary>A machine as the palette sees it: this device or a remote, its connection and its agents.</summary>
public sealed record PaletteMachine(string Id, string Label, bool IsLocal, bool Online, string? OfflineReason, bool CanReconnect, IReadOnlyList<PaletteAgent> Agents);

/// <summary>Everything the palette is built from, read once when it opens (so typing never reads live state).</summary>
public sealed record PaletteSnapshot(IReadOnlyList<PaletteMachine> Machines, bool CanReopenTab, bool TurnLive, bool ChatsPanelShown, bool PreviewPaneShown = false)
{
    public static readonly PaletteSnapshot Empty = new([], false, false, true);

    /// <summary>Reads the live app: each machine's connection and chat list, the tabs and the shown chat's turn.</summary>
    public static PaletteSnapshot Capture(GatewayPool pool, TabStore tabs, ChatHub hub, bool chatsPanelShown, bool previewPaneShown = false)
    {
        var machines = new List<PaletteMachine>();
        var places = pool.AgentPlaces();
        foreach (var host in pool.Hosts)
        {
            var catalog = host.Chats?.Catalog;
            var online = host.Service is { State: GatewayState.Connected } && catalog is not null;
            var reason = host.Problem ?? host.Service?.Error ?? (host.Service is { State: GatewayState.Connecting } ? "Connecting…" : "Not connected");
            var canReconnect = !online && host.Problem is null && host.Service is not null;
            var agents = (catalog?.Profiles ?? [])
                .Select(p => new PaletteAgent(p.Profile.Name, AgentLabels.Distinct(host.Id, p.Profile.Name, places), p.Profile.IsDefault, [.. p.Rows, .. p.Sourced]) { Color = p.Profile.Color, Glyph = p.Profile.Glyph })
                .ToList();
            machines.Add(new PaletteMachine(host.Id, host.Label, host.IsLocal, online, online ? null : reason, canReconnect, agents));
        }
        var turnLive = tabs.ActiveId is { } id && hub.Get(id) is { TurnLive: true };
        return new PaletteSnapshot(machines, tabs.CanReopen, turnLive, chatsPanelShown, previewPaneShown);
    }
}

/// <summary>One headed group of rows in the palette.</summary>
public sealed record PaletteSection(string Heading, IReadOnlyList<PaletteItem> Items, bool IsSearch = false);

/// <summary>
/// Builds the palette's rows from a snapshot and ranks them for a query. Chats from every machine and agent (source
/// groups like Matrix keep their badge), agents, and the actions Mercury has: each is a menu item, rail button or panel
/// control that exists, never a stub.
/// </summary>
public static class PaletteCatalog
{
    public const int RecentChats = 8, MaxChats = 8, MaxAgents = 4, MaxActions = 6;

    public static IReadOnlyList<PaletteItem> Build(PaletteSnapshot snapshot)
    {
        var items = new List<PaletteItem>();
        var showMachine = snapshot.Machines.Count > 1;
        var local = snapshot.Machines.FirstOrDefault(m => m.IsLocal);
        var defaultAgent = local?.Agents.FirstOrDefault(a => a.IsDefault)?.Name ?? "default";

        items.Add(Act("action:new-chat", PaletteAction.NewChat, "New chat", "⌘T", "create start conversation compose"));
        items.Add(Act("action:agents", PaletteAction.OpenAgents, "Agents", null, "agent manage create profiles"));
        items.Add(Act("action:settings", PaletteAction.OpenSettings, "Settings", "⌘,", "preferences appearance machines"));
        items.Add(Act("action:chats-panel", PaletteAction.ToggleChatsPanel, snapshot.ChatsPanelShown ? "Hide chats panel" : "Show chats panel", "⌘B", "sidebar toggle panel list"));
        items.Add(Act("action:preview-pane", PaletteAction.TogglePreviewPane, snapshot.PreviewPaneShown ? "Hide preview pane" : "Show preview pane", "⌥⌘P", "preview pane side panel page image pdf html browser toggle"));
        items.Add(Act("action:reopen-tab", PaletteAction.ReopenClosedTab, "Reopen closed tab", "⇧⌘T", "undo close restore tab",
            enabled: snapshot.CanReopenTab, reason: "No closed tab to reopen.", showWhenEmpty: snapshot.CanReopenTab));
        items.Add(Act("action:stop", PaletteAction.StopResponse, "Stop response", "⌘.", "interrupt cancel halt reply",
            enabled: snapshot.TurnLive, reason: "No reply is running in this chat.", showWhenEmpty: snapshot.TurnLive));

        foreach (var machine in snapshot.Machines)
        {
            var offline = machine.Online ? null : $"{machine.Label} is offline. This works again once it reconnects.";
            if (!machine.IsLocal || machine.CanReconnect)
                items.Add(Act($"action:reconnect:{machine.Id}", PaletteAction.ReconnectMachine, $"Reconnect {machine.Label}", null,
                    "connect retry offline online gateway machine", enabled: machine.CanReconnect,
                    reason: machine.Online ? $"{machine.Label} is connected." : machine.OfflineReason,
                    showWhenEmpty: machine.CanReconnect) with { Gateway = machine.Id, MachineLabel = machine.Label });

            foreach (var agent in machine.Agents)
            {
                var where = showMachine ? $"{agent.Label} · {machine.Label}" : agent.Label;
                var common = new PaletteItem($"agent:{machine.Id}/{agent.Name}", PaletteKind.Agent, agent.Label)
                {
                    Detail = showMachine ? machine.Label : null, Gateway = machine.Id, MachineLabel = machine.Label, Agent = agent.Name,
                    AgentLabel = agent.Label, Color = agent.Color, Glyph = agent.Glyph, Enabled = machine.Online, Reason = offline, ShowMachine = showMachine,
                    Keywords = $"agent {agent.Name} {machine.Label}", ShowWhenEmpty = false,
                };
                items.Add(common);
                items.Add(new PaletteItem($"action:new-chat:{machine.Id}/{agent.Name}", PaletteKind.Action, $"New chat with {agent.Label}")
                {
                    Action = PaletteAction.NewChatWith, Detail = showMachine ? machine.Label : null, Gateway = machine.Id, MachineLabel = machine.Label,
                    Agent = agent.Name, AgentLabel = agent.Label, Enabled = machine.Online, Reason = offline, ShowMachine = showMachine,
                    Keywords = $"create start conversation {agent.Name} {machine.Label}",
                });
                items.Add(new PaletteItem($"action:archived:{machine.Id}/{agent.Name}", PaletteKind.Action, $"Archived chats of {agent.Label}")
                {
                    Action = PaletteAction.ArchivedChats, Detail = showMachine ? machine.Label : null, Gateway = machine.Id, MachineLabel = machine.Label,
                    Agent = agent.Name, AgentLabel = agent.Label, Enabled = machine.Online, Reason = offline, ShowMachine = showMachine,
                    Keywords = $"archive unarchive restore delete history {agent.Name} {machine.Label} {where}",
                });
                foreach (var row in agent.Rows) items.Add(ChatItem(row, machine, agent, showMachine));
            }
        }
        return items;
    }

    private static PaletteItem Act(string id, PaletteAction action, string title, string? shortcut, string keywords,
        bool enabled = true, string? reason = null, bool showWhenEmpty = true) =>
        new(id, PaletteKind.Action, title) { Action = action, Shortcut = shortcut, Keywords = keywords, Enabled = enabled, Reason = enabled ? null : reason, ShowWhenEmpty = showWhenEmpty };

    private static PaletteItem ChatItem(SessionRow row, PaletteMachine machine, PaletteAgent agent, bool showMachine)
    {
        var source = ChatSources.Normalize(row.Source);
        var badge = ChatSources.GroupOf(source) is not null ? source : null;
        var people = ChatSources.PeopleLine(row);
        var preview = row.Preview is { Length: > 160 } p ? p[..160] : row.Preview;
        return new PaletteItem($"chat:{machine.Id}/{row.Profile}/{row.Id}", PaletteKind.Chat, row.DisplayTitle)
        {
            Chat = new SessionRef(row.Profile, row.Id, machine.Id), Gateway = machine.Id, MachineLabel = machine.Label,
            Agent = row.Profile, AgentLabel = agent.Label, Source = badge, PeopleLine = people, LastActive = row.LastActive,
            ShowMachine = showMachine,
            Detail = showMachine ? $"{agent.Label} · {machine.Label}" : agent.Label,
            Keywords = $"{agent.Label} {machine.Label} {(badge is null ? "" : ChatSources.Label(badge))} {people} {preview}",
        };
    }

    /// <summary>With nothing typed: the newest chats of every machine (a person's own and messaging ones, not automation runs), then the actions worth offering now.</summary>
    public static IReadOnlyList<PaletteSection> Recents(IReadOnlyList<PaletteItem> items)
    {
        var chats = items.Where(i => i.Kind == PaletteKind.Chat && !ChatSources.IsAutomation(i.Source) && i.Source != "cron")
            .OrderByDescending(i => i.LastActive).Take(RecentChats).ToList();
        var actions = items.Where(i => i.Kind == PaletteKind.Action && i.ShowWhenEmpty).ToList();
        var sections = new List<PaletteSection>();
        if (chats.Count > 0) sections.Add(new PaletteSection("Recent chats", chats));
        if (actions.Count > 0) sections.Add(new PaletteSection("Actions", actions));
        return sections;
    }

    /// <summary>The rows matching <paramref name="query"/>, grouped as chats, agents and actions, the group holding the best match first (as the reference palette).</summary>
    public static IReadOnlyList<PaletteSection> Rank(IReadOnlyList<PaletteItem> items, FuzzyQuery query)
    {
        if (query.IsEmpty) return Recents(items);
        var byKind = new Dictionary<PaletteKind, List<(PaletteItem Item, double Score)>>
        {
            [PaletteKind.Chat] = [], [PaletteKind.Agent] = [], [PaletteKind.Action] = [],
        };
        foreach (var item in items)
        {
            if (!byKind.TryGetValue(item.Kind, out var list)) continue;
            var score = FuzzyMatcher.Score(query, item.LowerTitle, item.LowerKeywords);
            if (score > 0) list.Add((item, score));
        }
        var sections = new List<(PaletteSection Section, double Best, int Order)>();
        Add(PaletteKind.Chat, "Chats", MaxChats, 0);
        Add(PaletteKind.Agent, "Agents", MaxAgents, 1);
        Add(PaletteKind.Action, "Actions", MaxActions, 2);
        return [.. sections.OrderByDescending(s => s.Best).ThenBy(s => s.Order).Select(s => s.Section)];

        void Add(PaletteKind kind, string heading, int max, int order)
        {
            var list = byKind[kind];
            if (list.Count == 0) return;
            var top = list.OrderByDescending(e => e.Score).ThenByDescending(e => e.Item.LastActive).Take(max).Select(e => e.Item).ToList();
            sections.Add((new PaletteSection(heading, top), list.Max(e => e.Score), order));
        }
    }
}
