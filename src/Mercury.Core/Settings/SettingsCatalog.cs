namespace Mercury.Core.Settings;

/// <summary>Whose a settings area is: Mercury's own (kept on this Mac), the agent picked at the top of the page
/// (its <c>config.yaml</c>, on its own machine), or facts to read.</summary>
public enum SettingsScope { App, Agent, Info }

/// <summary>One setting row: its label, the note under it, an optional hint of when it applies, and extra words the
/// search also matches ("compaction" finds the compression rows).</summary>
public sealed record SettingDef(string Key, string Label, string? Note = null, string? Applies = null, string? Keywords = null);

/// <summary>A card of rows under one heading.</summary>
public sealed record SettingsPanel(string Key, string Title, string Icon, IReadOnlyList<SettingDef> Rows);

/// <summary>An entry in the page's left rail; its panels show one under another on the right.</summary>
public sealed record SettingsArea(string Key, string Title, string Icon, SettingsScope Scope, string Intro, IReadOnlyList<SettingsPanel> Panels);

/// <summary>
/// Every row the Settings page shows, in order. The page renders controls per <see cref="SettingDef.Key"/>; the
/// catalog holds the words, so search and the rail work from one list. Hermes-owned wording follows the reference
/// client (<c>app/settings/constants.ts</c> field labels and descriptions, <c>i18n/en.ts</c> sessions copy).
/// </summary>
public static class SettingsCatalog
{
    public const string SetUpInHermes = "Set up in Hermes desktop";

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
        new("appearance", "Appearance", "palette", SettingsScope.App,
            "How Mercury looks. Kept on this Mac.",
        [
            new("theme", "Theme", "sun",
            [
                new("theme-mode", "Light or dark", "Mercury follows macOS (System Settings › Appearance), in the reference client's default palette.", Keywords: "dark light mode colour color"),
            ]),
            new("chat-colors", "Chat colours", "swatch",
            [
                new("chat-colors", "Coloured chats", "Give a chat a colour from its menu › Appearance. Clearing takes every chat's colour off.", Keywords: "color colour appearance"),
            ]),
        ]),
        new("sessions", "Sessions", "archive", SettingsScope.Agent,
            "Chat history for the agent picked above. Saved in its config.yaml, so Hermes desktop and the CLI follow it too.",
        [
            new("archive", "Archive", "archive",
            [
                new("auto-archive", "Auto-archive stale chats",
                    "Automatically archive chats you haven't touched in a while. Pinned chats are never archived, and nothing is deleted — archived chats just leave the list.",
                    "the gateway checks at most once a day", "sessions retention hide"),
                new("archived-chats", "Archived chats", "Unarchive chats or delete them permanently.", Keywords: "archive restore"),
            ]),
        ]),
        new("model", "Model", "cube", SettingsScope.Agent,
            "The model and limits of the agent picked above. Saved in its config.yaml.",
        [
            new("main-model", "Main model", "cube",
            [
                new("default-model", "Default Model", "Used for new chats unless you pick a different model in the composer.", "applies to new chats", "llm provider"),
            ]),
            new("long-chats", "Long chats", "layers",
            [
                new("compression-enabled", "Auto-Compression", "Summarize older context when conversations get large.", Keywords: "compaction compress context"),
                new("compression-threshold", "Compression Threshold",
                    "Compress once the context passes this share of the model's window. Windows under 512K never compress below 75% unless this is set above it.",
                    Keywords: "compaction compress context percent"),
                new("compression-protect", "Protected Recent Messages", "The fewest recent messages kept word for word when older ones are summarized.", Keywords: "compaction compress tail"),
                new("compression-model", "Compression model", "The auxiliary model that writes the summaries.", Keywords: "compaction auxiliary"),
            ]),
            new("subagents", "Subagents", "branch",
            [
                new("delegation-model", "Subagent Model", "The model delegated subagents use. Empty inherits the main model.", Keywords: "delegation delegate"),
                new("delegation-parallel", "Parallel Subagents", "The most subagents that run at once, per batch and in the background.", Keywords: "delegation delegate concurrent children"),
                new("delegation-timeout", "Subagent Timeout", "Seconds a subagent may go without progress before it is stopped. 0 means no limit; otherwise at least 30.", Keywords: "delegation delegate child"),
                new("delegation-effort", "Subagent Reasoning Effort", "How hard subagents think. Inherit uses the agent's own effort.", Keywords: "delegation delegate reasoning thinking"),
            ]),
        ]),
        new("machines", "Machines", "server", SettingsScope.Info,
            "Where your agents run, and the machines Hermes can reach. Remotes come from Hermes desktop's Settings › Gateways.",
        [
            new("connections", "Connections", "server",
            [
                new("machine-list", "Saved connections", "Every machine running Hermes that this app can reach.", Keywords: "gateway remote device machine"),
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
                new("version-hermes", "Hermes", "The version each connected machine runs.", Keywords: "version gateway machine"),
            ]),
        ]),
    ];

    private static string FooterNote(string id) => id switch
    {
        Shell.FooterItems.AnthropicWeek => "Your plan's 7-day usage, when the chat's provider reports it.",
        Shell.FooterItems.AnthropicSession => "Your plan's 5-hour usage, when the chat's provider reports it.",
        Shell.FooterItems.Context => "How full the shown chat's context window is; click it for the breakdown.",
        Shell.FooterItems.Cache => "Time left on the shown chat's prompt cache.",
        _ => "The shown chat's approval mode.",
    };

    public static SettingsArea? Find(string key) => Areas.FirstOrDefault(a => a.Key == key);

    /// <summary>A row's label by key (a control's accessible name), or the key itself for an unknown one.</summary>
    public static string Label(string row) =>
        Areas.SelectMany(a => a.Panels).SelectMany(p => p.Rows).FirstOrDefault(r => r.Key == row)?.Label ?? row;

    /// <summary>The DOM id of a panel, for the rail's jump links.</summary>
    public static string PanelId(string panelKey) => $"settings-panel-{panelKey}";
}
