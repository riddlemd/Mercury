namespace Mercury.Core.Tabs;

/// <summary>A stored session: the gateway holding it (<c>local</c> is this device), the profile that owns it, its id.</summary>
public sealed record SessionRef(string Profile, string SessionId, string Gateway = Mercury.Core.Gateway.GatewayRegistry.LocalId);

/// <summary>
/// One chat tab. <see cref="Id"/> is the tab's identity for its whole life; <see cref="Session"/> is null
/// for a new chat until its first prompt mints a session, so a tab never changes identity when that happens.
/// </summary>
public sealed record ChatTab(Guid Id, string Profile, SessionRef? Session, string Title, string Draft,
    string Gateway = Mercury.Core.Gateway.GatewayRegistry.LocalId)
{
    /// <summary>The unsent message this new chat took over from a chat that was archived or deleted, while its
    /// "Restored your unsent message" notice shows; null once dismissed.</summary>
    public string? RestoredDraft { get; init; }

    /// <summary>Set on a collaboration group's tab (the group file's key): the tab shows that group, not a chat, and has no session.</summary>
    public string? Group { get; init; }
}

/// <summary>
/// The open chat tabs and which is active. Rules: a session is open in at most one tab (opening it again
/// focuses that tab); new tabs open right of the active one; closing the active tab activates its right
/// neighbour, else its left one. Thread-safe; <see cref="Changed"/> fires after every change, outside the lock.
/// </summary>
public sealed class TabStore
{
    private const int ClosedHistory = 20;
    private readonly Lock _lock = new();
    private readonly List<ChatTab> _tabs = [];
    private readonly Stack<(ChatTab Tab, int Index)> _closed = new();
    private Guid? _activeId;

    public event Action? Changed;

    public IReadOnlyList<ChatTab> Tabs { get { lock (_lock) return [.. _tabs]; } }

    public Guid? ActiveId { get { lock (_lock) return _activeId; } }

    public ChatTab? Active { get { lock (_lock) return _tabs.Find(t => t.Id == _activeId); } }

    /// <summary>A closed tab is waiting to be reopened (File ▸ Reopen Closed Tab).</summary>
    public bool CanReopen { get { lock (_lock) return _closed.Count > 0; } }

    public ChatTab? Find(Guid id) { lock (_lock) return _tabs.Find(t => t.Id == id); }

    public ChatTab? FindBySession(SessionRef session) { lock (_lock) return _tabs.Find(t => t.Session == session); }

    /// <summary>Focuses the tab holding <paramref name="session"/>, or opens one for it.</summary>
    public ChatTab OpenSession(SessionRef session, string title) => Mutate(() =>
    {
        if (_tabs.Find(t => t.Session == session) is { } existing)
        {
            _activeId = existing.Id;
            return existing;
        }
        return InsertAndActivate(new ChatTab(Guid.NewGuid(), session.Profile, session, title, "", session.Gateway));
    });

    /// <summary>
    /// Shows a bot's Bot Chat <paramref name="session"/> (its current tip): the tab already on it comes forward; else a tab
    /// titled <paramref name="title"/> left on an older compression segment of that bot moves to it (Repointed, so the
    /// caller reloads its transcript); else a tab opens. The bot never ends with two Bot Chat tabs.
    /// </summary>
    public (ChatTab Tab, bool Repointed) FrontBotChat(string gateway, string profile, SessionRef session, string title, bool activate = true) => Mutate(() =>
    {
        var previous = _activeId;
        bool Mine(ChatTab t) => t.Session is { } s && s.Gateway == gateway && s.Profile == profile;
        var exact = _tabs.Find(t => t.Session == session);
        var stale = _tabs.Where(t => t.Id != exact?.Id && Mine(t) && t.Title == title).ToList();
        ChatTab tab;
        var repointed = false;
        if (exact is not null) tab = exact with { Title = title };
        else if (stale.Count > 0)
        {
            tab = stale[0] with { Session = session, Title = title };
            stale.RemoveAt(0);
            repointed = true;
        }
        else tab = new ChatTab(Guid.NewGuid(), profile, session, title, "", gateway);
        foreach (var extra in stale) { _tabs.RemoveAll(t => t.Id == extra.Id); if (_activeId == extra.Id) _activeId = null; }
        var index = IndexOf(tab.Id);
        if (index >= 0) _tabs[index] = tab;
        else InsertAndActivate(tab);
        // Not activating (an all-members send must stay on the group tab): the tab opens behind, the one in front stays.
        _activeId = activate || previous is null || IndexOf(previous.Value) < 0 ? tab.Id : previous;
        return (tab, repointed);
    });

    /// <summary>Focuses the tab showing collaboration group <paramref name="key"/>, or opens one (right of the active tab).</summary>
    public ChatTab OpenGroup(string key, string title) => Mutate(() =>
    {
        if (_tabs.Find(t => t.Group == key) is { } existing)
        {
            _activeId = existing.Id;
            return existing;
        }
        return InsertAndActivate(new ChatTab(Guid.NewGuid(), "", null, title, "") { Group = key });
    });

    /// <summary>Opens a new, session-less chat for <paramref name="profile"/> on <paramref name="gateway"/>.</summary>
    public ChatTab NewChat(string profile, string title = "New chat", string gateway = Mercury.Core.Gateway.GatewayRegistry.LocalId) =>
        Mutate(() => InsertAndActivate(new ChatTab(Guid.NewGuid(), profile, null, title, "", gateway)));

    /// <summary>
    /// A new chat's first prompt minted <paramref name="session"/>. If another tab already shows that session
    /// (it was opened from the panel meanwhile), that duplicate closes and this tab keeps the session.
    /// </summary>
    public void BindSession(Guid tabId, SessionRef session) => Mutate(() =>
    {
        var index = IndexOf(tabId);
        if (index < 0) return false;
        if (_tabs.FindIndex(t => t.Session == session && t.Id != tabId) is var dup and >= 0)
        {
            if (_activeId == _tabs[dup].Id) _activeId = tabId;
            _tabs.RemoveAt(dup);
            index = IndexOf(tabId);
        }
        _tabs[index] = _tabs[index] with { Session = session, Profile = session.Profile, Gateway = session.Gateway };
        return true;
    });

    public void Activate(Guid id) => Mutate(() =>
    {
        if (IndexOf(id) < 0 || _activeId == id) return false;
        _activeId = id;
        return true;
    });

    public void Close(Guid id) => Mutate(() => CloseCore(id));

    public void CloseOthers(Guid keep) => Mutate(() =>
    {
        if (IndexOf(keep) < 0) return false;
        foreach (var t in _tabs.Where(t => t.Id != keep).ToList()) Remember(t);
        _tabs.RemoveAll(t => t.Id != keep);
        _activeId = keep;
        return true;
    });

    public void CloseToTheRight(Guid id) => Mutate(() =>
    {
        var index = IndexOf(id);
        if (index < 0 || index == _tabs.Count - 1) return false;
        var right = _tabs.Skip(index + 1).ToList();
        foreach (var t in right) Remember(t);
        _tabs.RemoveRange(index + 1, right.Count);
        if (right.Any(t => t.Id == _activeId)) _activeId = id;
        return true;
    });

    /// <summary>Closes every tab; each can be reopened, newest first, as a single close can.</summary>
    public void CloseAll() => Mutate(() =>
    {
        if (_tabs.Count == 0) return false;
        // Remembered last-to-first so reopening brings the leftmost back first, at its old place.
        for (var i = _tabs.Count - 1; i >= 0; i--) Remember(_tabs[i], i);
        _tabs.Clear();
        _activeId = null;
        return true;
    });

    /// <summary>Reopens the most recently closed tab where it was (its session focuses instead if it is open again).</summary>
    public ChatTab? ReopenClosed() => Mutate(() =>
    {
        while (_closed.TryPop(out var entry))
        {
            if (entry.Tab.Session is { } s && _tabs.Find(t => t.Session == s) is { } open)
            {
                _activeId = open.Id;
                return open;
            }
            if (entry.Tab.Group is { } group && _tabs.Find(t => t.Group == group) is { } shown)
            {
                _activeId = shown.Id;
                return shown;
            }
            var tab = entry.Tab with { Id = Guid.NewGuid() };
            _tabs.Insert(Math.Min(entry.Index, _tabs.Count), tab);
            _activeId = tab.Id;
            return tab;
        }
        return null;
    });

    /// <summary>Moves a tab to <paramref name="index"/> (clamped), as a drag-reorder does.</summary>
    public void Move(Guid id, int index) => Mutate(() =>
    {
        var from = IndexOf(id);
        if (from < 0) return false;
        var to = Math.Clamp(index, 0, _tabs.Count - 1);
        if (from == to) return false;
        var tab = _tabs[from];
        _tabs.RemoveAt(from);
        _tabs.Insert(to, tab);
        return true;
    });

    /// <summary>Ctrl+Tab / Ctrl+Shift+Tab: the next or previous tab, wrapping.</summary>
    public void ActivateRelative(int step) => Mutate(() =>
    {
        if (_tabs.Count < 2) return false;
        var index = Math.Max(0, IndexOf(_activeId ?? Guid.Empty));
        _activeId = _tabs[((index + step) % _tabs.Count + _tabs.Count) % _tabs.Count].Id;
        return true;
    });

    /// <summary>Cmd+1..8 picks that tab; Cmd+9 the last, as browsers do.</summary>
    public void ActivateNumber(int number) => Mutate(() =>
    {
        if (_tabs.Count == 0 || number < 1 || number > 9) return false;
        var index = number == 9 ? _tabs.Count - 1 : number - 1;
        if (index >= _tabs.Count) return false;
        _activeId = _tabs[index].Id;
        return true;
    });

    // Emptying the box also retires a restored-draft notice: there is nothing left to restore.
    public void SetDraft(Guid id, string draft) => Update(id, t =>
        t.Draft == draft ? t : t with { Draft = draft, RestoredDraft = draft.Trim().Length == 0 ? null : t.RestoredDraft });

    /// <summary>
    /// A chat went away (archived or deleted): its tab closes. If the tab held an unsent message, that message isn't
    /// lost: a new chat for the same agent takes the tab's place with it, showing a notice (the reference client's
    /// "Restored your unsent message"). Returns the new tab, or null when nothing was kept.
    /// </summary>
    public ChatTab? RetireSession(SessionRef session) => Mutate(() =>
    {
        var index = _tabs.FindIndex(t => t.Session == session);
        if (index < 0) return null;
        var gone = _tabs[index];
        if (gone.Draft.Trim().Length == 0)
        {
            CloseCore(gone.Id);
            return null;
        }
        var kept = new ChatTab(Guid.NewGuid(), gone.Profile, null, "New chat", gone.Draft, gone.Gateway) { RestoredDraft = gone.Draft };
        _tabs[index] = kept;
        if (_activeId == gone.Id) _activeId = kept.Id;
        return kept;
    });

    /// <summary>The notice's ×: it goes, the message stays.</summary>
    public void DismissRestoredDraft(Guid id) => Update(id, t => t.RestoredDraft is null ? t : t with { RestoredDraft = null });

    /// <summary>The notice's Undo: the message goes back out of this chat, but only while the box still holds it
    /// unchanged (<paramref name="liveText"/>); once edited, Undo only dismisses. True when the box should empty.</summary>
    public bool UndoRestoredDraft(Guid id, string liveText)
    {
        var cleared = false;
        Update(id, t =>
        {
            if (t.RestoredDraft is null) return t;
            cleared = liveText == t.RestoredDraft;
            return t with { RestoredDraft = null, Draft = cleared ? "" : t.Draft };
        });
        return cleared;
    }

    public void SetTitle(Guid id, string title) => Update(id, t => t.Title == title ? t : t with { Title = title });

    /// <summary>Renames every tab showing <paramref name="session"/> (the panel learnt a new title).</summary>
    public void SetTitle(SessionRef session, string title) => Mutate(() =>
    {
        var index = _tabs.FindIndex(t => t.Session == session);
        if (index < 0 || _tabs[index].Title == title) return false;
        _tabs[index] = _tabs[index] with { Title = title };
        return true;
    });

    private static bool Belongs(ChatTab t, string gateway, string profile) =>
        t.Gateway == gateway && t.Profile == profile || t.Session is { } s && s.Gateway == gateway && s.Profile == profile;

    /// <summary>An agent was deleted on <paramref name="gateway"/>: every tab of it closes, new chats and unsent drafts
    /// included (there is nothing left to send to), and none stays in the reopen history. Returns how many closed.</summary>
    public int CloseAgent(string gateway, string profile)
    {
        var closed = 0;
        Mutate(() =>
        {
            var gone = _tabs.Where(t => Belongs(t, gateway, profile)).Select(t => t.Id).ToHashSet();
            var kept = _closed.Reverse().Where(e => !Belongs(e.Tab, gateway, profile)).ToList();
            var historyChanged = kept.Count != _closed.Count;
            if (historyChanged)
            {
                _closed.Clear();
                foreach (var e in kept) _closed.Push(e);
            }
            if (gone.Count == 0) return historyChanged;
            var activeIndex = IndexOf(_activeId ?? Guid.Empty);
            closed = _tabs.RemoveAll(t => gone.Contains(t.Id));
            if (!_tabs.Any(t => t.Id == _activeId))
                _activeId = _tabs.Count == 0 ? null : _tabs[Math.Min(Math.Max(activeIndex, 0), _tabs.Count - 1)].Id;
            return true;
        });
        return closed;
    }

    /// <summary>An agent's id changed on its machine: its tabs follow it (their sessions live in the renamed folder).
    /// Returns the tabs that changed.</summary>
    public IReadOnlyList<Guid> RenameAgent(string gateway, string from, string to)
    {
        List<Guid> changed = [];
        Mutate(() =>
        {
            for (var i = 0; i < _tabs.Count; i++)
            {
                if (!Belongs(_tabs[i], gateway, from)) continue;
                _tabs[i] = Renamed(_tabs[i], gateway, from, to);
                changed.Add(_tabs[i].Id);
            }
            // The reopen history is renamed too, so a reopened tab opens in the agent's folder under its new name.
            var history = _closed.Reverse().ToList();
            var historyChanged = history.Any(e => Belongs(e.Tab, gateway, from));
            if (historyChanged)
            {
                _closed.Clear();
                foreach (var e in history) _closed.Push((Renamed(e.Tab, gateway, from, to), e.Index));
            }
            return changed.Count > 0 || historyChanged;
        });
        return changed;
    }

    private static ChatTab Renamed(ChatTab t, string gateway, string from, string to) => t with
    {
        Profile = t.Profile == from && t.Gateway == gateway ? to : t.Profile,
        Session = t.Session is { } s && s.Gateway == gateway && s.Profile == from ? s with { Profile = to } : t.Session,
    };

    public TabSnapshot Snapshot() { lock (_lock) return new TabSnapshot([.. _tabs], _activeId); }

    /// <summary>Restores saved tabs, dropping duplicate sessions and a stale active id.</summary>
    public void Restore(TabSnapshot snapshot) => Mutate(() =>
    {
        _tabs.Clear();
        _closed.Clear();
        foreach (var tab in snapshot.Tabs)
            if (tab.Session is null || _tabs.All(t => t.Session != tab.Session))
                if (_tabs.All(t => t.Id != tab.Id) && (tab.Group is null || _tabs.All(t => t.Group != tab.Group))) _tabs.Add(tab);
        _activeId = _tabs.Any(t => t.Id == snapshot.ActiveId) ? snapshot.ActiveId : _tabs.FirstOrDefault()?.Id;
        return true;
    });

    private ChatTab InsertAndActivate(ChatTab tab)
    {
        var active = IndexOf(_activeId ?? Guid.Empty);
        _tabs.Insert(active < 0 ? _tabs.Count : active + 1, tab);
        _activeId = tab.Id;
        return tab;
    }

    private bool CloseCore(Guid id)
    {
        var index = IndexOf(id);
        if (index < 0) return false;
        Remember(_tabs[index], index);
        _tabs.RemoveAt(index);
        if (_activeId == id)
            _activeId = _tabs.Count == 0 ? null : _tabs[Math.Min(index, _tabs.Count - 1)].Id;
        return true;
    }

    private void Remember(ChatTab tab, int? index = null)
    {
        _closed.Push((tab, index ?? IndexOf(tab.Id)));
        if (_closed.Count > ClosedHistory)
        {
            var keep = _closed.Take(ClosedHistory).Reverse().ToList();
            _closed.Clear();
            foreach (var e in keep) _closed.Push(e);
        }
    }

    private int IndexOf(Guid id) => _tabs.FindIndex(t => t.Id == id);

    private void Update(Guid id, Func<ChatTab, ChatTab> change) => Mutate(() =>
    {
        var index = IndexOf(id);
        if (index < 0) return false;
        var updated = change(_tabs[index]);
        if (ReferenceEquals(updated, _tabs[index])) return false;
        _tabs[index] = updated;
        return true;
    });

    private void Mutate(Func<bool> change)
    {
        bool changed;
        lock (_lock) changed = change();
        if (changed) Changed?.Invoke();
    }

    private T Mutate<T>(Func<T> change)
    {
        T result;
        lock (_lock) result = change();
        Changed?.Invoke();
        return result;
    }
}

/// <summary>What <see cref="TabStore"/> persists across launches.</summary>
public sealed record TabSnapshot(IReadOnlyList<ChatTab> Tabs, Guid? ActiveId);
