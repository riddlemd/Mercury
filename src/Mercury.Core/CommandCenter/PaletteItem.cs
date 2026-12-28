using Mercury.Core.Tabs;

namespace Mercury.Core.CommandCenter;

public enum PaletteKind { Chat, Agent, Action, Hit }

/// <summary>What an action row does. The list holds only what Mercury has: each maps to a menu item, a rail button or a
/// panel control that already exists.</summary>
public enum PaletteAction
{
    NewChat, NewChatWith, OpenAgents, OpenSettings, ToggleChatsPanel, ReopenClosedTab, StopResponse, ArchivedChats, ReconnectMachine, TogglePreviewPane,
}

/// <summary>
/// One row of the palette. Chats, agents and actions are built when it opens (<see cref="PaletteCatalog"/>); hits are
/// full-text matches a gateway answered with (<see cref="ContentSearch"/>). The lower-cased strings are computed once so
/// filtering a few hundred rows per keystroke costs no allocation.
/// </summary>
public sealed record PaletteItem(string Id, PaletteKind Kind, string Title)
{
    /// <summary>Second line or trailing text: the agent and machine of a chat, an action's shortcut.</summary>
    public string? Detail { get; init; }

    public string Gateway { get; init; } = Mercury.Core.Gateway.GatewayPool.LocalId;
    public string MachineLabel { get; init; } = "";
    public string? Agent { get; init; }
    public string? AgentLabel { get; init; }

    /// <summary>An agent row's colour, as its orb in the chats panel.</summary>
    public string? Color { get; init; }

    /// <summary>An agent row's own letter or emoji; null shows the first letter of its title.</summary>
    public string? Glyph { get; init; }

    /// <summary>The chat's source (matrix, telegram, cron…) when it didn't start in the app; shown as its badge.</summary>
    public string? Source { get; init; }

    public string? PeopleLine { get; init; }
    public string? Snippet { get; init; }
    public DateTimeOffset LastActive { get; init; }
    public SessionRef? Chat { get; init; }
    public PaletteAction? Action { get; init; }
    public string? Shortcut { get; init; }

    public bool Enabled { get; init; } = true;

    /// <summary>Why a disabled row can't run; the footer and tooltip say it.</summary>
    public string? Reason { get; init; }

    /// <summary>Shown with nothing typed. A row that is only worth finding by name (Archived chats of each agent) is false.</summary>
    public bool ShowWhenEmpty { get; init; }

    /// <summary>The machine's name is worth showing: more than one machine is registered.</summary>
    public bool ShowMachine { get; init; }

    public string? Keywords { get; init; }

    internal string LowerTitle { get; } = Title.ToLowerInvariant();

    private string? _lowerKeywords;
    internal string LowerKeywords => _lowerKeywords ??= (Keywords ?? "").ToLowerInvariant();
}
