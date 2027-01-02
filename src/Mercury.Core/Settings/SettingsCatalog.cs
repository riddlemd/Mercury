namespace Mercury.Core.Settings;

/// <summary>Whose a settings area is: Mercury's own (kept on this Mac), one agent's (its <c>config.yaml</c> and
/// home, on its own machine), or facts to read.</summary>
public enum SettingsScope { App, Agent, Info }

/// <summary>One setting row: its label, the note under it, an optional hint of when it applies, extra words the
/// search also matches ("compaction" finds the compression rows), and whether its control is a block drawn under
/// the text (a list, an editor) rather than beside it.</summary>
public sealed record SettingDef(string Key, string Label, string? Note = null, string? Applies = null, string? Keywords = null, bool Below = false);

/// <summary>A card of rows under one heading.</summary>
public sealed record SettingsPanel(string Key, string Title, string Icon, IReadOnlyList<SettingDef> Rows);

/// <summary>An entry in the page's left rail; its panels show one under another on the right.</summary>
public sealed record SettingsArea(string Key, string Title, string Icon, SettingsScope Scope, string Intro, IReadOnlyList<SettingsPanel> Panels);

/// <summary>
/// Every row the Settings page shows, in order. The page renders controls per <see cref="SettingDef.Key"/>; the
/// catalog holds the words, so search and the rail work from one list. Agent-scoped settings are not here: they live
/// on each agent's own page (<see cref="AgentSettingsCatalog"/>).
/// </summary>
public static class SettingsCatalog
{
    public static readonly IReadOnlyList<SettingsArea> Areas =
    [
        new("interface", "Interface", "layout", SettingsScope.App,
            "How Mercury's window is laid out. Kept on this Mac.",
        [
            new("chats-panel", "Chats panel", "panel",
            [
                new("chats-panel-shown", "Show the chats panel", "The list of chats beside the tabs. ⌘B or the rail's Chats button toggles it too.", Keywords: "sidebar hide collapse"),
                new("chats-panel-width", "Panel width", $"In pixels, {Shell.ShellLayout.MinChatsWidth}–{Shell.ShellLayout.MaxChatsWidth}. Dragging the panel's edge sets it too; double-click the edge to reset.", Keywords: "sidebar size"),
                new("panel-order", "Hand-picked order", "Machines, agents and chats you dragged into place in the chats panel. Reset puts them back in their natural order.", Keywords: "sort drag reorder"),
            ]),
            new("footer", "Footer", "gauge",
            [
                .. Shell.FooterItems.All.Select(i => new SettingDef($"footer-{i.Id}", i.Label, FooterNote(i.Id), Keywords: "status bar gauge meter")),
                new("footer-reset", "Default footer", "Shows the default gauges in their default order. Drag a gauge in the footer to move it.", Keywords: "status bar reset"),
            ]),
        ]),
        new("notifications", "Notifications", "bell", SettingsScope.App,
            "When a chat needs you while Mercury's window is in the background, Mercury shows a notification and flashes its taskbar button (a Dock bounce on macOS). Kept on this Mac.",
        [
            new("notify-general", "Notifications", "bell",
            [
                new("notify-allow", "Allow notifications", "Off turns off every notification and the taskbar flash or Dock bounce.", Keywords: "alert attention flash bounce dock taskbar toast"),
            ]),
            new("notify-events", "Notify me when", "chat",
            [
                new("notify-approval", "An agent needs approval", "A command or change waits for you to allow it.", Keywords: "alert attention approve permission"),
                new("notify-question", "An agent has a question", "The agent asked you something and waits for the answer.", Keywords: "alert attention clarify input question"),
                new("notify-finished", "An agent finished", "A reply finished. Shows its first line.", Keywords: "alert attention done complete turn"),
                new("notify-failed", "An agent hit an error", "A turn stopped with an error.", Keywords: "alert attention error failed turn"),
            ]),
            new("notify-sound-panel", "Sound", "bell",
            [
                new("notify-sound", "Play sound", "Notifications play the system's notification sound.", Keywords: "alert audio mute silent noise"),
            ]),
        ]),
        new("collab-groups", "Collab Groups", "bot", SettingsScope.App,
            "Bots on several machines working on one project. These are the starting points for new groups and members; a group's own page changes that group. Kept on this Mac, and shared with every Mercury that reaches the same machines once they hold a group store.",
        [
            new("collab-create", "New group", "bot",
            [
                new("new-group", "New group", "Makes a group in the group store on your machines from the defaults below, then opens it.", Keywords: "create collaboration group team"),
            ]),
            new("collab-store", "Group store", "server",
            [
                new("group-store", "Group store on your machines", "Groups live on the Hermes machines themselves (in each one's Hermes home, under mercury/groups), reached through the connection Mercury already has: every Mercury that reaches the same machines sees the same groups. Import group file… adds groups from markdown files you pick.", Keywords: "collaboration group sync store machines import file home mirror", Below: true),
            ]),
            new("collab-rules", "Default rules", "doc",
            [
                new("collab-rules-template", "Rules template", "The rules every new group starts with, and what Reset to default in a group's Rules brings back. Use {group}, {goal}, {repo} and {members}.", Keywords: "collaboration group markdown placeholders reset", Below: true),
            ]),
            new("collab-identity", "Member instructions", "user",
            [
                new("collab-identity", "Identity line", "The first line of a new agent's instructions (SOUL.md), above the group's rules. Use {group} and {machine}.", Keywords: "collaboration group soul member agent instructions"),
            ]),
            new("collab-new", "New groups and members", "sliders",
            [
                new("collab-handoff", "Hand off work that needs another member's tags", "New groups tell members to hand work that needs another member's tags (another OS, architecture or hardware) to that member.", Keywords: "collaboration group option"),
                new("collab-max-exchanges", "Messages before checking with you", "How many messages members may trade before they check with you. Empty means no limit.", Keywords: "collaboration group max exchanges limit"),
                new("collab-needs-approval", "Needs your approval", "What new groups tell members to wait for your say-so on.", Keywords: "collaboration group merge push release issue delete approval", Below: true),
                new("collab-leader", "Leader", "None, or the first member added to a new group leads it.", Keywords: "collaboration group lead"),
                new("collab-clone", "New agents copy", "Which agent a new member's agent is copied from.", Keywords: "collaboration group clone new agent"),
                new("collab-name-pattern", "New agent name", "The name Add member suggests. Use {group} and {machine}.", Keywords: "collaboration group profile name pattern"),
            ]),
            new("collab-messages", "Messages to members", "user",
            [
                new("collab-broadcast-mark", "Mark messages sent from the group", "Start a message sent from the group with a line naming it, so each bot knows it is group work: \"[To all members of <group>]\" for All members, \"[Via <group> group]\" for one member. It also lets Mercury recognise your sends after a restart and keep their threads.", Keywords: "collaboration group broadcast all members prefix"),
            ]),
            new("collab-conversation", "Conversation", "sliders",
            [
                new("collab-fold-acks", "Fold acknowledgements in the Conversation", "Two or more thanks, \"sounds good\" or sign-offs in a row between the same two members collapse into one line in a thread, with a count. Off lists each one.", Keywords: "collaboration group conversation chatter acknowledgements ack fold thanks"),
                new("collab-loop-after", "Call it a loop after N acknowledgements in a row", "A thread whose last messages are this many acknowledgements between two members gets a Loop alert. From 2 to 20.", Keywords: "collaboration group conversation loop alert chatter acknowledgements"),
            ]),
            new("collab-peers", "Peer links", "server",
            [
                new("collab-peer-bind", "Open a machine to the others", "Tailscale only binds a machine's API server to its own Tailscale address (100.64.0.0/10). All networks binds 0.0.0.0, reachable from anywhere that machine is.", Keywords: "collaboration group peer link tailscale tailnet bind 0.0.0.0 network api server host"),
                new("collab-peer-restart", "Restart gateways automatically", "Off asks in Link machines' confirm, with a box to leave the restart out. On restarts a gateway when linking needs it. Running work on that machine is interrupted.", Keywords: "collaboration group peer link restart gateway"),
            ]),
        ]),
        new("boards", "Boards", "layers", SettingsScope.App,
            "Your defaults for group task boards. New group boards start from these, and your token is used for boards at the default address. Kept on this Mac: the token never leaves this computer.",
        [
            new("boards-vikunja", "Vikunja defaults", "layers",
            [
                new("boards-address", "Address", "The default board web address, e.g. https://tasks.example.com. Empty means no default.", Keywords: "vikunja board url server kanban tasks"),
                new("boards-every", "Check every", "Minutes between board checks for a new group's board, from 1 to 1440.", Keywords: "vikunja board kanban interval minutes schedule"),
                new("boards-token", "Your Vikunja token", "Create it in Vikunja under Settings › API tokens, for your own account (read access to tasks and your user). Used for any group's board at the default address that has no token of its own. Checked with the board before it is kept; never sent anywhere else.", Keywords: "vikunja board kanban api access token secret password account", Below: true),
            ]),
        ]),
        new("appearance", "Appearance", "palette", SettingsScope.App,
            "How Mercury looks. Kept on this Mac.",
        [
            new("theme", "Theme", "sun",
            [
                new("theme-mode", "Light or dark", "Mercury follows macOS (System Settings › Appearance), in the reference client's default palette.", Keywords: "dark light mode colour color"),
            ]),
        ]),
        new("agents", "Agents", "bot", SettingsScope.Info,
            "Each agent keeps its own settings, on its own machine.",
        [
            new("agent-settings", "Agent settings", "bot",
            [
                new("agent-settings", "Agent settings live on each agent's page",
                    "Model, long chats, subagents, chat history and archive, keys, skills, actions and the rest are set per agent. Open Agents and pick one.",
                    Keywords: "model compression compaction archive auto-archive subagent delegation keys providers skills tools memory instructions"),
            ]),
        ]),
        new("machines", "Machines", "server", SettingsScope.Info,
            "Where your agents run: this Mac and the remote machines in this Mac's shared gateway list.",
        [
            new("connections", "Connections", "server",
            [
                new("machine-list", "Saved connections", "Every machine running Hermes that this app can reach.", Keywords: "gateway remote device machine", Below: true),
            ]),
            new("hermes-versions", "Hermes versions", "info",
            [
                new("plugin-auto-update", "Keep the Mercury plugin up to date automatically",
                    "Off asks before each update. On updates a machine's out-of-date plugin by itself and restarts its gateway once no agent there is working, only where a service brings the gateway back.",
                    Keywords: "mercury plugin update automatic restart gateway"),
                new("machine-versions", "Hermes on each machine",
                    "Checked when a machine connects. Updating waits for its running chats to finish, restarts Hermes there and reconnects.",
                    Keywords: "version update upgrade hermes machine channel stable canary", Below: true),
            ]),
        ]),
        new("about", "About", "info", SettingsScope.Info,
            "Version details for this app and your machines.",
        [
            new("versions", "Versions", "info",
            [
                new("version-mercury", "Mercury", "This app.", Keywords: "version build"),
                new("version-riftway", "Riftway", "The desktop framework Mercury runs on.", Keywords: "version framework"),
                new("version-dotnet", ".NET", "The runtime Mercury runs on.", Keywords: "version runtime dotnet"),
            ]),
        ]),
    ];

    private static string FooterNote(string id) => id switch
    {
        Shell.FooterItems.Machine => "Which machine the shown chat is on, at the footer's far left.",
        Shell.FooterItems.AnthropicWeek => "Your plan's 7-day usage, when the chat's provider reports it.",
        Shell.FooterItems.AnthropicSession => "Your plan's 5-hour usage, when the chat's provider reports it.",
        Shell.FooterItems.Context => "How full the shown chat's context window is; click it for the breakdown.",
        Shell.FooterItems.Cache => "Time left on the shown chat's prompt cache.",
        _ => "The shown chat's approval mode.",
    };

    public static SettingsArea? Find(string key) => Areas.FirstOrDefault(a => a.Key == key);

    /// <summary>A row's label by key (a control's accessible name) in either catalog, or the key itself for an unknown one.</summary>
    public static string Label(string row) =>
        Areas.Concat(AgentSettingsCatalog.Areas).SelectMany(a => a.Panels).SelectMany(p => p.Rows).FirstOrDefault(r => r.Key == row)?.Label ?? row;

    /// <summary>The DOM id of a panel, for the rail's jump links.</summary>
    public static string PanelId(string panelKey) => $"settings-panel-{panelKey}";
}

/// <summary>
/// The rows of one agent's page, in the reference client's agent-page groups (who it is, how it thinks, what it can
/// use, how it works on its own, advanced). Hermes-owned wording follows the reference client
/// (<c>app/agent-settings/overview-copy.ts</c>, <c>app/settings/constants.ts</c>, <c>i18n/en.ts</c>).
/// </summary>
public static class AgentSettingsCatalog
{
    public static readonly IReadOnlyList<SettingsArea> Areas =
    [
        new("who", "Who it is", "user", SettingsScope.Agent,
            "How this agent looks, what it is called, and the persona every chat starts from.",
        [
            new("identity", "Name & color", "swatch",
            [
                new("agent-name", "Name", "What the agent is called across the app. Any text; blank shows its id.", Keywords: "rename display title"),
                new("agent-id", "ID", "The agent's folder and command name (lowercase letters, digits, - and _). Changing it renames the folder and any wrapper scripts.", Keywords: "rename id folder alias profile"),
                new("agent-color", "Color", "The colour of its orb across the app.", Keywords: "colour appearance orb custom hex"),
                new("agent-glyph", "Letter", "The letter or emoji on its orb. Empty uses the first letter of its name.", Keywords: "glyph emoji initial icon orb"),
            ]),
            new("instructions", "Instructions", "doc",
            [
                new("instructions", "SOUL.md", "The system prompt and persona for this agent. Every new chat starts from it. Saved with Save; leaving with unsaved changes asks first.",
                    Keywords: "system prompt persona soul", Below: true),
            ]),
            new("style", "Conversation style", "chat",
            [
                new("personality", "Personality", "A tone added to this agent's instructions. Changing it applies to all of its chats from their next message.", Keywords: "style tone"),
                new("voice", "Voice", "The text-to-speech service used when the agent speaks.", Keywords: "tts speech audio"),
            ]),
        ]),
        new("thinks", "How it thinks", "cube", SettingsScope.Agent,
            "The models this agent thinks with and what it keeps between chats. Saved in its config.yaml.",
        [
            new("main-model", "AI model", "cube",
            [
                new("default-model", "Default Model", "Used for new chats unless you pick a different model in the composer.", "applies to new chats", "llm provider ai model"),
            ]),
            new("long-chats", "Long chats", "layers",
            [
                new("compression-enabled", "Auto-Compression", "Summarize older context when conversations get large.", Keywords: "compaction compress context"),
                new("compression-threshold", "Compression Threshold",
                    "Compress once the context passes this share of the model's window. Windows under 512K never compress below 75% unless this is set above it.",
                    Keywords: "compaction compress context percent"),
                new("compression-protect", "Protected Recent Messages", "The fewest recent messages kept word for word when older ones are summarized.", Keywords: "compaction compress tail"),
                new("compression-model", "Compression model", "The auxiliary model that writes the summaries. Auto uses the main model.", Keywords: "compaction auxiliary"),
            ]),
            new("subagents", "Subagents", "branch",
            [
                new("delegation-model", "Subagent Model", "The model delegated subagents use. Inherit uses the main model.", Keywords: "delegation delegate provider"),
                new("delegation-parallel", "Parallel Subagents", "The most subagents that run at once, per batch and in the background.", Keywords: "delegation delegate concurrent children"),
                new("delegation-timeout", "Subagent Timeout", "Seconds a subagent may go without progress before it is stopped. 0 means no limit; otherwise at least 30.", Keywords: "delegation delegate child"),
                new("delegation-effort", "Subagent Reasoning Effort", "How hard subagents think. Inherit uses the agent's own effort.", Keywords: "delegation delegate reasoning thinking"),
                new("model-routes", "Model routes", "Named models the agent picks between for each subagent. List them cheapest first. While routes are on, each subagent runs on the route the agent picks (or the default), and the Subagent Model above isn't used.",
                    Keywords: "delegation delegate routes model_map options default order cheapest backend", Below: true),
            ]),
            new("memory", "Memory", "brain",
            [
                new("memory-enabled", "Memory", "Notes the agent keeps across chats (MEMORY.md).", Keywords: "remember notes"),
                new("user-profile-enabled", "USER.md", "What it knows about you.", Keywords: "memory user profile"),
            ]),
            new("providers", "AI providers & keys", "key",
            [
                new("provider-accounts", "Accounts", "Sign-ins this agent uses to reach models (OAuth). Signing in opens the provider's page in your browser.", Keywords: "oauth login sign in provider", Below: true),
                new("provider-keys", "API keys", "Keys saved in this agent's .env. A saved key shows only its last characters.", Keywords: "env api key secret token provider", Below: true),
            ]),
            new("usage", "Usage", "gauge",
            [
                new("usage-chats", "Chats", "How many chats this agent has on its machine.", Keywords: "count history"),
            ]),
        ]),
        new("uses", "What it can use", "tool", SettingsScope.Agent,
            "Apps, know-how, actions and logins this agent may use.",
        [
            new("connected-apps", "Connected apps", "plug",
            [
                new("mcp-servers", "MCP servers", "Apps it can read and act in. A server added here is saved in this agent's config.yaml.", Keywords: "mcp connectors apps integrations", Below: true),
            ]),
            new("skills", "Skills", "book",
            [
                new("skills", "Skills", "Know-how it follows for a kind of task.", Keywords: "skill", Below: true),
            ]),
            new("actions", "Actions", "tool",
            [
                new("toolsets", "Actions", "Things it can do, like search the web or run code. One that needs a key opens its setup.", Keywords: "tools toolsets setup keys", Below: true),
            ]),
            new("plugins", "Plugins", "puzzle",
            [
                new("plugins", "Plugins", "Extra features from Hermes Market.", Keywords: "plugin market", Below: true),
            ]),
            new("website-logins", "Website logins", "globe",
            [
                new("real-profile", "Use my browser's sign-ins", "Lets the agent's browser start from a copy of your default browser's cookies and logins. Off deletes the copy on next use.", Keywords: "browser cookies real profile"),
                new("vault-sources", "Login sources", "Where the agent finds saved logins: its own vault and any password manager you unlock.", Keywords: "vault password manager bitwarden 1password", Below: true),
                new("vault-items", "Saved logins", "Logins the agent can use to sign in to sites. Passwords are never shown again after saving.", Keywords: "vault password login site", Below: true),
            ]),
        ]),
        new("own", "How it works on its own", "clock", SettingsScope.Agent,
            "Where people reach this agent, what it runs on a schedule, and when it checks with you.",
        [
            new("chat-apps", "Chat apps", "chat",
            [
                new("chat-apps", "Chat apps", "Talk to it from Telegram, Discord or Slack. Keys are saved in this agent's .env; changes apply when its gateway restarts.", Keywords: "messaging telegram discord slack platform", Below: true),
            ]),
            new("routines", "Routines", "clock",
            [
                new("routines", "Routines", "Tasks it runs on a schedule. Manage them on the Scheduled jobs page.", Keywords: "cron schedule jobs", Below: true),
            ]),
            new("approvals", "Ask before acting", "shield",
            [
                new("approval-mode", "Ask before acting", "How the agent's risky commands get approved, in every chat of this agent.", Keywords: "approval safety manual smart"),
            ]),
            new("archive", "Chat history", "archive",
            [
                new("auto-archive", "Auto-archive stale chats",
                    "Automatically archive chats you haven't touched in a while. Pinned chats are never archived, and nothing is deleted — archived chats just leave the list.",
                    "the gateway checks at most once a day", "sessions retention hide"),
                new("archived-chats", "Archived chats", "Unarchive chats or delete them permanently.", Keywords: "archive restore unarchive delete", Below: true),
            ]),
        ]),
        new("project", "Project", "branch", SettingsScope.Agent,
            "The repository this agent works on, and its specs.",
        [
            new("project", "Project folder", "folder",
            [
                new("project-folder", "Project folder", "The repository this agent works on: type a folder, or choose one of the projects and repositories Hermes knows on its machine. Its specs are read from here: the checkout on main when the repository has worktrees.", Keywords: "project repo repository git specs openspec worktree workspace choose pick"),
            ]),
            new("specs", "Specs", "doc",
            [
                new("specs", "Specs", "Open changes, current specs and archived changes from the project's openspec folder (OpenSpec).", Keywords: "openspec spec change proposal tasks design requirements", Below: true),
            ]),
        ]),
        new("advanced", "Advanced", "sliders", SettingsScope.Agent,
            "Where this agent works, its folder, and removing it.",
        [
            new("workspace", "Workspace", "folder",
            [
                new("workspace", "Working folder", "Where its commands start (terminal.cwd). Empty uses the folder the gateway starts in.", Keywords: "cwd directory folder terminal"),
            ]),
            new("agent-folder", "Agent", "bot",
            [
                new("agent-path", "Agent folder", "Its settings, skills, memory and chats.", Keywords: "path home directory copy"),
                new("agent-duplicate", "Duplicate", "A new agent with this one's settings, skills and instructions.", Keywords: "clone copy"),
            ]),
            new("danger", "Danger", "alert",
            [
                new("agent-delete", "Delete agent", "Deletes the agent and its folder, with its chats, memory and skills. This can't be undone.", Keywords: "remove"),
            ]),
        ]),
    ];

    public static SettingsArea? Find(string key) => Areas.FirstOrDefault(a => a.Key == key);
}
