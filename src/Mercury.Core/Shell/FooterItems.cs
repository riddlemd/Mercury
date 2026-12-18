namespace Mercury.Core.Shell;

/// <summary>The gauges the footer can show; the person picks which (right-click) and their order (drag).</summary>
public static class FooterItems
{
    public const string Machine = "machine";
    public const string AnthropicWeek = "anthropic-week";
    public const string AnthropicSession = "anthropic-session";
    public const string Context = "context";
    public const string Cache = "cache";
    public const string Approvals = "approvals";

    /// <summary>Every item, in the menu's order, with its menu label.</summary>
    public static readonly IReadOnlyList<(string Id, string Label)> All =
    [
        (Machine, "Machine"),
        (AnthropicWeek, "Anthropic weekly limit"),
        (AnthropicSession, "Anthropic 5-hour limit"),
        (Context, "Context window"),
        (Cache, "Prompt cache"),
        (Approvals, "Approvals"),
    ];

    /// <summary>What shows before the person picks, left to right.</summary>
    public static readonly IReadOnlyList<string> Default = [Machine, AnthropicWeek, Context, Cache, Approvals];

    /// <summary>Items added after people had saved a footer of their own: each is offered to such a footer once (at the
    /// front), then never again, so turning it off sticks (<see cref="ShellLayout.WithIntroducedFooterItems"/>).</summary>
    public static readonly IReadOnlyList<string> Introduced = [Machine];

    public static bool Known(string id) => All.Any(i => i.Id == id);
}
