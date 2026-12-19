using Mercury.Core.Sessions;
using Mercury.Core.Tabs;

namespace Mercury.Core.CommandCenter;

/// <summary>What the palette asks the window to do; the app implements it with its tabs, windows, pages and menus.</summary>
public interface IPaletteHost
{
    /// <summary>Opens a stored chat the way a click on its panel row does (its own tab, or its window's focus); <paramref name="newWindow"/> opens it in a window of its own.</summary>
    void OpenChat(SessionRef chat, string title, bool newWindow);

    /// <summary>A new chat for <paramref name="agent"/> on <paramref name="gateway"/>; a null agent is this device's default.</summary>
    void NewChat(string gateway, string? agent);

    void OpenAgentPage(string gateway, string agent, string? area = null, string? panel = null);

    /// <summary>Any other action: Agents, Settings, the panel toggle, reopen, stop, reconnect.</summary>
    void Run(PaletteAction action, PaletteItem item);
}

/// <summary>A chat opens through one path, whoever asks: the chats panel's row click or the command palette.</summary>
public static class ChatOpening
{
    /// <summary>Focuses the chat's own window if it has one, else opens or focuses its tab; the tab, or null when a window took it.
    /// A messaging chat is no different: its send guard lives on the session, not on how it was reached.</summary>
    public static ChatTab? Open(TabStore tabs, Func<SessionRef, bool> tryFocusWindow, SessionRef session, string title) =>
        tryFocusWindow(session) ? null : tabs.OpenSession(session, title);
}

/// <summary>What the palette draws, as one immutable snapshot.</summary>
public sealed record PaletteView(bool IsOpen, string Query, IReadOnlyList<PaletteSection> Sections, IReadOnlyList<PaletteItem> Rows,
    string? ActiveId, string? Hint, IReadOnlyList<string> SearchNotes, string? SearchStatus)
{
    public static readonly PaletteView Closed = new(false, "", [], [], null, null, [], null);

    public PaletteItem? Active => ActiveId is null ? null : Rows.FirstOrDefault(r => r.Id == ActiveId);
}

/// <summary>
/// The command palette (⌘K): jump to a chat, agent or action by name, and search the contents of every machine's chats.
/// Rows are built once when it opens and filtered in memory per keystroke (no gateway call for titles); content hits stream
/// in under "Search all chats" as <see cref="ContentSearch"/> gets them.
/// </summary>
public sealed class CommandPaletteState : IDisposable
{
    public const string SearchHeading = "Search all chats";
    public const string HitHint = "Opens the chat; the matched message isn't marked in the transcript.";

    private readonly Func<PaletteSnapshot> _capture;
    private readonly ContentSearch _search;
    private readonly IPaletteHost _host;
    private readonly Lock _lock = new();
    private IReadOnlyList<PaletteItem> _items = [];
    private IReadOnlyDictionary<string, string> _agentLabels = new Dictionary<string, string>();
    private IReadOnlyDictionary<string, string> _machineLabels = new Dictionary<string, string>();
    private bool _showMachine;
    private string _query = "";
    private string? _activeId;
    private bool _open;
    private PaletteView _view = PaletteView.Closed;

    public CommandPaletteState(Func<PaletteSnapshot> capture, ContentSearch search, IPaletteHost host)
    {
        (_capture, _search, _host) = (capture, search, host);
        _search.Changed += OnSearchChanged;
    }

    public event Action? Changed;

    public PaletteView View { get { lock (_lock) return _view; } }

    public bool IsOpen => View.IsOpen;

    public void Toggle()
    {
        if (IsOpen) Close(); else Open();
    }

    public void Open()
    {
        var snapshot = _capture();
        var items = PaletteCatalog.Build(snapshot);
        lock (_lock)
        {
            _items = items;
            _showMachine = snapshot.Machines.Count > 1;
            _agentLabels = snapshot.Machines.SelectMany(m => m.Agents.Select(a => (Key: $"{m.Id}/{a.Name}", a.Label))).ToDictionary(x => x.Key, x => x.Label);
            _machineLabels = snapshot.Machines.ToDictionary(m => m.Id, m => m.Label);
            (_query, _activeId, _open) = ("", null, true);
            Rebuild();
        }
        _search.Clear();
        Changed?.Invoke();
    }

    public void Close()
    {
        lock (_lock)
        {
            if (!_open) return;
            (_open, _query, _activeId, _view) = (false, "", null, PaletteView.Closed);
        }
        _search.Clear();
        Changed?.Invoke();
    }

    public void SetQuery(string text)
    {
        lock (_lock)
        {
            if (!_open || text == _query) return;
        }
        // The search first, so the rebuild below never shows the previous query's hits under this one.
        _search.Query(text);
        lock (_lock)
        {
            (_query, _activeId) = (text, null);
            Rebuild();
        }
        Changed?.Invoke();
    }

    /// <summary>Arrow keys: <paramref name="by"/> rows down (negative up), wrapping at the ends.</summary>
    public void Move(int by)
    {
        lock (_lock)
        {
            if (_view.Rows.Count == 0) return;
            var at = Math.Max(0, IndexOf(_view.ActiveId ?? _view.Rows[0].Id));
            Select((at + by % _view.Rows.Count + _view.Rows.Count) % _view.Rows.Count);
        }
        Changed?.Invoke();
    }

    public void First() { lock (_lock) Select(0); Changed?.Invoke(); }

    public void Last() { lock (_lock) Select(_view.Rows.Count - 1); Changed?.Invoke(); }

    public void Hover(string id)
    {
        lock (_lock)
        {
            if (!_open || _activeId == id || IndexOf(id) < 0) return;
            Select(IndexOf(id));
        }
        Changed?.Invoke();
    }

    /// <summary>Runs the highlighted row (Enter; <paramref name="inWindow"/> is ⌘Enter, a chat in a window of its own). A row that can't run
    /// stays open and returns why. Returns null when the row ran or nothing was highlighted.</summary>
    public string? Activate(bool inWindow = false) => Activate(View.Active, inWindow);

    public string? Activate(string id, bool inWindow = false) => Activate(View.Rows.FirstOrDefault(r => r.Id == id), inWindow);

    private string? Activate(PaletteItem? item, bool inWindow)
    {
        if (item is null) return null;
        if (!item.Enabled) return item.Reason ?? "Not available now.";
        Close();
        switch (item.Kind)
        {
            case PaletteKind.Chat or PaletteKind.Hit when item.Chat is { } chat:
                _host.OpenChat(chat, item.Title, inWindow);
                break;
            case PaletteKind.Agent:
                _host.OpenAgentPage(item.Gateway, item.Agent!);
                break;
            case PaletteKind.Action:
                switch (item.Action)
                {
                    case PaletteAction.NewChatWith: _host.NewChat(item.Gateway, item.Agent); break;
                    case PaletteAction.NewChat: _host.NewChat(Mercury.Core.Gateway.GatewayRegistry.LocalId, null); break;
                    case PaletteAction.ArchivedChats: _host.OpenAgentPage(item.Gateway, item.Agent!, "archive", "archived-chats"); break;
                    case { } action: _host.Run(action, item); break;
                }
                break;
        }
        return null;
    }

    private void OnSearchChanged()
    {
        lock (_lock)
        {
            if (!_open) return;
            Rebuild();
        }
        Changed?.Invoke();
    }

    private int IndexOf(string id)
    {
        for (var i = 0; i < _view.Rows.Count; i++) if (_view.Rows[i].Id == id) return i;
        return -1;
    }

    // Callers hold the lock.
    private void Select(int index)
    {
        if (_view.Rows.Count == 0) return;
        _activeId = _view.Rows[Math.Clamp(index, 0, _view.Rows.Count - 1)].Id;
        _view = _view with { ActiveId = _activeId, Hint = HintFor(_view.Rows.First(r => r.Id == _activeId)) };
    }

    private static string? HintFor(PaletteItem item) => !item.Enabled ? item.Reason : item.Kind == PaletteKind.Hit ? HitHint : null;

    // Callers hold the lock. Local rows first, then the content search's: hits the local rows already show are dropped.
    private void Rebuild()
    {
        var query = FuzzyQuery.Parse(_query);
        var sections = PaletteCatalog.Rank(_items, query).ToList();
        var shown = sections.SelectMany(s => s.Items).Where(i => i.Chat is not null).Select(i => i.Chat!).ToHashSet();
        var notes = new List<string>();
        string? status = null;
        var state = _search.State;
        if (_query.Trim().Length >= ContentSearch.MinQueryLength)
        {
            var hits = state.Hits.Where(h => !shown.Contains(h.Ref)).Select(HitItem).ToList();
            foreach (var m in state.Machines)
                if (m.Status is SearchStatus.Offline) notes.Add($"{m.Label} is offline; its chats weren't searched.");
                else if (m.Status is SearchStatus.TimedOut) notes.Add(m.Message ?? $"{m.Label} didn't answer in time.");
                else if (m.Status is SearchStatus.Failed) notes.Add($"{m.Label}: search failed" + (string.IsNullOrWhiteSpace(m.Message) ? "." : $" ({Short(m.Message)})."));
            status = state.Pending ? "Searching…" : state.Hits.Count == 0 ? $"No chat's contents match “{_query.Trim()}”." : null;
            if (hits.Count > 0 || state.Pending || notes.Count > 0 || status is not null) sections.Add(new PaletteSection(SearchHeading, hits, IsSearch: true));
        }
        var rows = sections.SelectMany(s => s.Items).ToList();
        var active = _activeId is not null && rows.Any(r => r.Id == _activeId) ? _activeId : rows.Count > 0 ? rows[0].Id : null;
        _view = new PaletteView(_open, _query, sections, rows, active, active is null ? null : HintFor(rows.First(r => r.Id == active)), notes, status);
    }

    private static string Short(string text) => text.Length > 80 ? text[..80] + "…" : text;

    private PaletteItem HitItem(SearchHit hit)
    {
        var label = _agentLabels.GetValueOrDefault($"{hit.Gateway}/{hit.Profile}", hit.Profile);
        var machine = _machineLabels.GetValueOrDefault(hit.Gateway, hit.Gateway);
        var source = ChatSources.GroupOf(hit.Source) is not null ? ChatSources.Normalize(hit.Source) : null;
        return new PaletteItem($"hit:{hit.Gateway}/{hit.Profile}/{hit.SessionId}", PaletteKind.Hit, hit.DisplayTitle)
        {
            Chat = hit.Ref, Gateway = hit.Gateway, MachineLabel = machine, Agent = hit.Profile, AgentLabel = label, Source = source,
            Snippet = hit.Snippet, LastActive = hit.LastActive, ShowMachine = _showMachine,
            Detail = _showMachine ? $"{label} · {machine}" : label,
        };
    }

    public void Dispose() => _search.Changed -= OnSearchChanged;
}
