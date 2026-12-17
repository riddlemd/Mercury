namespace Mercury.Core.Agents;

/// <summary>Where the Agents page is: the directory, or one agent (on one machine) and the panel open over it.</summary>
public sealed record AgentsView(string? Gateway, string? Agent, string? Panel)
{
    public static readonly AgentsView Directory = new(null, null, null);

    public bool IsDirectory => Agent is null;

    public static AgentsView Of(string gateway, string agent, string? panel = null) => new(gateway, agent, panel);
}

/// <summary>
/// The Agents page's navigation and its one unsaved state, the Instructions draft. While the draft differs from the
/// saved text, any move away is held and the person asked (the reference client's "Leave without saving?"):
/// <see cref="Discard"/> drops the draft and makes the held move; <see cref="KeepEditing"/> stays.
/// </summary>
public sealed class AgentsPageState
{
    private string _saved = "";
    private string? _draft;
    private int _revision;

    public AgentsView View { get; private set; } = AgentsView.Directory;

    /// <summary>A move held because the draft is unsaved; the page shows the leave dialog while set.</summary>
    public AgentsView? Held { get; private set; }

    // Leaving the page altogether (the rail's Chats, "Chat with agent") held the same way; run on Discard.
    private Action? _heldLeave;

    /// <summary>Leaves the Agents page by running <paramref name="leave"/> now, or after the person discards an unsaved
    /// draft (false while held).</summary>
    public bool TryLeave(Action leave)
    {
        if (!Dirty)
        {
            leave();
            return true;
        }
        (_heldLeave, Held) = (leave, View);
        Changed?.Invoke();
        return false;
    }

    public event Action? Changed;

    public bool Dirty => _draft is not null;

    /// <summary>What the editor shows: the draft, else the saved text.</summary>
    public string Text => _draft ?? _saved;

    /// <summary>Moves the page; held (and false) while the draft is unsaved.</summary>
    public bool Go(AgentsView next)
    {
        if (next == View) return true;
        if (Dirty)
        {
            Held = next;
            Changed?.Invoke();
            return false;
        }
        View = next;
        Changed?.Invoke();
        return true;
    }

    public void KeepEditing()
    {
        (Held, _heldLeave) = (null, null);
        Changed?.Invoke();
    }

    public void Discard()
    {
        _draft = null;
        var leave = _heldLeave;
        if (Held is { } next) View = leave is null ? next : AgentsView.Directory;
        (Held, _heldLeave) = (null, null);
        Changed?.Invoke();
        leave?.Invoke();
    }

    /// <summary>The instructions were (re)loaded from the gateway; an unsaved draft is dropped with the old text.</summary>
    public void Loaded(string saved)
    {
        _saved = saved;
        _draft = null;
        Changed?.Invoke();
    }

    /// <summary>The person typed; typing back to the saved text is not a change.</summary>
    public void Edit(string text)
    {
        _draft = text == _saved ? null : text;
        _revision++;
        Changed?.Invoke();
    }

    /// <summary>The revision a save starts from, to hand back to <see cref="Saved"/>.</summary>
    public int Revision => _revision;

    /// <summary>A save of <paramref name="text"/> started at <paramref name="revision"/> finished: it is the saved text now,
    /// and the draft clears only if nothing was typed meanwhile.</summary>
    public void Saved(string text, int revision)
    {
        _saved = text;
        if (revision == _revision) _draft = null;
        else if (_draft == text) _draft = null;
        Changed?.Invoke();
    }
}

/// <summary>The one-line values of the agent page's rows, in the reference client's words.</summary>
public static class AgentSummaries
{
    public static readonly IReadOnlyList<(string Mode, string Label, string Hint)> ApprovalModes =
    [
        ("manual", "Manual", "Ask before risky commands"),
        ("smart", "Smart", "A model approves the safe ones"),
        ("off", "Off", "Never ask"),
    ];

    /// <summary>The 8 colors of the reference client's Name & color sheet (its mask hues, in its order).</summary>
    public static readonly IReadOnlyList<string> Colors = ["#0000f2", "#6d28d9", "#b0124f", "#c40d0d", "#a33f00", "#f2f200", "#00f279", "#00f2f2"];

    public static string OnOf(int on, int total) => total == 0 ? "None" : $"{on} of {total} on";

    public static string Routines(IReadOnlyList<RoutineRow> routines)
    {
        if (routines.Count == 0) return "None";
        var failing = routines.Count(r => r.Failing);
        var text = routines.Count == 1 ? "1 routine" : $"{routines.Count} routines";
        return failing > 0 ? $"{text} · {failing} failing" : text;
    }

    public static string ChatApps(IReadOnlyList<ChatAppRow> apps)
    {
        var on = apps.Where(a => a.Enabled && a.Configured).Select(a => a.Name).ToList();
        return on.Count == 0 ? "Not set up" : string.Join(", ", on);
    }

    public static string Plugins(IReadOnlyList<PluginRow> plugins) =>
        plugins.Count(p => p.Enabled) is var on and > 0 ? (on == 1 ? "1 on" : $"{on} on") : "None";

    public static string Approval(string mode) => ApprovalModes.FirstOrDefault(m => m.Mode == mode).Label ?? mode;

    public static string Memory(AgentSettings s) => (s.MemoryEnabled, s.UserProfileEnabled) switch
    {
        (true, true) => "Memory and user profile on",
        (true, false) => "Memory on",
        (false, true) => "User profile on",
        _ => "Off",
    };

    /// <summary>"1.3M tokens", "45.2k tokens", "812 tokens".</summary>
    public static string Tokens(long tokens) => tokens switch
    {
        >= 1_000_000 => $"{tokens / 1_000_000.0:0.#}M tokens",
        >= 1_000 => $"{tokens / 1_000.0:0.#}k tokens",
        _ => $"{tokens} tokens",
    };
}
