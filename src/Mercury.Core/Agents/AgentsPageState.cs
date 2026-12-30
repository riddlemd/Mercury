namespace Mercury.Core.Agents;

/// <summary>Where the Agents page is: the directory, or one agent on one machine.</summary>
public sealed record AgentsView(string? Gateway, string? Agent)
{
    public static readonly AgentsView Directory = new(null, null);

    public bool IsDirectory => Agent is null;

    public static AgentsView Of(string gateway, string agent) => new(gateway, agent);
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

    /// <summary>The area (and panel in it) the agent page shows first, left by the chats panel's agent menu ("Edit
    /// instructions…"); the page takes it once it opens.</summary>
    public (string Area, string? Panel)? PendingArea { get; private set; }

    /// <summary>A new agent asked for from the chats panel, on a machine: blank (a machine header's +) or a duplicate of
    /// <c>CloneFrom</c> (an agent's "Duplicate…"). The directory takes it once it shows and opens its create dialog.</summary>
    public (string Gateway, string? CloneFrom)? PendingCreate { get; private set; }

    /// <summary>The folder (by id) a pending create is for: the new agent is put in it when the create finishes. Null for a loose agent.</summary>
    public string? PendingCreateFolder { get; private set; }

    /// <summary>Moves to an agent's page (optionally at an area and panel) for a caller outside the page. False when an unsaved
    /// draft holds the move.</summary>
    public bool OpenAgent(string gateway, string agent, string? area = null, string? panel = null)
    {
        PendingArea = area is null ? null : (area, panel);
        return Go(AgentsView.Of(gateway, agent));
    }

    /// <summary>Opens the directory with the create dialog for machine <paramref name="gateway"/>, blank or as a duplicate of
    /// <paramref name="cloneFrom"/>.</summary>
    public void RequestCreate(string gateway, string? cloneFrom = null, string? folderId = null)
    {
        (PendingCreate, PendingCreateFolder) = ((gateway, cloneFrom), folderId);
        Go(AgentsView.Directory);
    }

    public (string Area, string? Panel)? TakePendingArea()
    {
        var area = PendingArea;
        PendingArea = null;
        return area;
    }

    public (string Gateway, string? CloneFrom)? TakePendingCreate()
    {
        var pending = PendingCreate;
        (PendingCreate, PendingCreateFolder) = (null, null);
        return pending;
    }

    /// <summary>The pending create with the folder it is for.</summary>
    public (string Gateway, string? CloneFrom, string? FolderId)? TakePendingCreateTarget()
    {
        var folder = PendingCreateFolder;
        return TakePendingCreate() is { } pending ? (pending.Gateway, pending.CloneFrom, folder) : null;
    }

    /// <summary>An agent was deleted: a page showing it goes back to the directory.</summary>
    public void AgentGone(string gateway, string agent)
    {
        if (View == AgentsView.Of(gateway, agent)) LeaveGone();
        Deleted?.Invoke(gateway, agent);
    }

    /// <summary>An agent was deleted on a machine (gateway, profile): the chats panel's folders let go of it.</summary>
    public event Action<string, string>? Deleted;

    /// <summary>An agent was renamed on a machine (gateway, old profile, new profile): a folder member filed by name follows.</summary>
    public event Action<string, string, string>? Renamed;

    /// <summary>An agent was renamed: a page showing it follows it to its new id.</summary>
    public void AgentRenamed(string gateway, string from, string to)
    {
        if (View == AgentsView.Of(gateway, from)) Go(AgentsView.Of(gateway, to));
        Renamed?.Invoke(gateway, from, to);
    }

    // A gone agent's unsaved draft has nowhere to be saved: drop it and leave.
    private void LeaveGone()
    {
        _draft = null;
        View = AgentsView.Directory;
        Changed?.Invoke();
    }

    private readonly List<AgentCreation> _creations = [];

    /// <summary>Agents being created (or whose create ended badly and wasn't dismissed), oldest first.</summary>
    public IReadOnlyList<AgentCreation> Creations
    {
        get { lock (_creations) return [.. _creations]; }
    }

    /// <summary>A create finished and its agent is in the list. The page opens it if its dialog still waits.</summary>
    public event Action<AgentCreation>? Created;

    /// <summary>Starts a create that runs on without the page: whoever started it may close its dialog, leave the page or
    /// stop waiting. Null when that machine is already creating an agent of that name.</summary>
    public AgentCreation? StartCreate(AgentCreation creation, AgentsClient agents, Func<Task> refresh)
    {
        lock (_creations)
        {
            if (_creations.Any(c => c.Gateway == creation.Gateway && c.Name == creation.Name && c.State == CreationState.Running)) return null;
            _creations.RemoveAll(c => c.Gateway == creation.Gateway && c.Name == creation.Name);
            _creations.Add(creation);
        }
        creation.Changed += () => Changed?.Invoke();
        Changed?.Invoke();
        _ = Run(creation, agents, refresh);
        return creation;
    }

    private async Task Run(AgentCreation creation, AgentsClient agents, Func<Task> refresh)
    {
        // A refresh that broke after the create succeeded leaves it Done; nobody awaits this task, so it must not escape.
        try { await creation.RunAsync(agents, refresh).ConfigureAwait(false); }
        catch (Exception) when (creation.State == CreationState.Done) { }
        if (creation.State == CreationState.Done)
        {
            lock (_creations) _creations.Remove(creation);
            Created?.Invoke(creation);
        }
        Changed?.Invoke();
    }

    /// <summary>Drops a failed or stopped create's note.</summary>
    public void DismissCreation(AgentCreation creation)
    {
        lock (_creations) _creations.Remove(creation);
        Changed?.Invoke();
    }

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

    /// <summary>Drops the draft and makes the held move, if any (the leave dialog); with nothing held it is the
    /// Instructions card's own Discard.</summary>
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
    public void Loaded(string saved, AgentsView? owner = null)
    {
        if (!Shown(owner)) return;
        _saved = saved;
        _draft = null;
        Changed?.Invoke();
    }

    // A read or save answers for the agent it started on; once the page shows another agent, its answer is not that agent's text.
    private bool Shown(AgentsView? owner) => owner is null || View.IsDirectory || owner == View;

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
    public void Saved(string text, int revision, AgentsView? owner = null)
    {
        if (!Shown(owner)) return;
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

    public static string Plugins(IReadOnlyList<PluginRow> plugins) =>
        plugins.Count(p => p.Enabled) is var on and > 0 ? (on == 1 ? "1 on" : $"{on} on") : "None";

    /// <summary>The archive list's line under a chat: when it was last used and how long it is.</summary>
    public static string ArchivedLine(ArchivedChat chat, DateTimeOffset now)
    {
        var count = chat.Messages == 1 ? "1 message" : $"{chat.Messages} messages";
        if (chat.LastActive is not { } at) return count;
        var days = (int)Math.Floor((now - at).TotalDays);
        var when = days <= 0 ? "today" : days == 1 ? "yesterday" : days < 30 ? $"{days} days ago" : at.ToLocalTime().ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture);
        return $"{when} · {count}";
    }

    /// <summary>What a key row says beside its name: its last characters when set, else that it isn't.</summary>
    public static string KeyState(bool isSet, string? redacted) => !isSet ? "Not set" : string.IsNullOrWhiteSpace(redacted) ? "Set" : redacted.Trim();
}
