namespace Mercury.Core.Preview;

/// <summary>One open preview. Owned by the chat tab that opened it (shown only while that chat is in front) unless pinned.</summary>
public sealed record PreviewTab(Guid Id, PreviewTarget Target, Guid? Owner, PreviewOrigin Origin, bool Pinned = false, int Revision = 0, bool Missing = false, bool ShowSource = false);

/// <summary>
/// A window's preview pane: its tabs, which is in front for each chat, its width and whether it is collapsed. Rules after
/// the reference client's preview store: a tab belongs to the chat that opened it and shows only there, a pinned tab
/// shows in every chat, opening a page again reuses the page tab in front, opening a file again fronts its tab, and an
/// explicit open reveals a collapsed pane. Thread-safe; <see cref="Changed"/> fires after each change, outside the lock.
/// </summary>
public sealed class PreviewPaneState(int width = PreviewPaneState.DefaultWidth, bool collapsed = true)
{
    public const int MinWidth = 300, MaxWidth = 900, DefaultWidth = 460;

    private readonly Lock _lock = new();
    private readonly List<PreviewTab> _tabs = [];
    private readonly Dictionary<Guid, Guid> _selected = [];
    private Guid? _selectedForNoChat;
    private int _width = Math.Clamp(width, MinWidth, MaxWidth);
    private bool _collapsed = collapsed;

    public event Action? Changed;

    public int Width { get { lock (_lock) return _width; } }

    public bool Collapsed { get { lock (_lock) return _collapsed; } }

    public IReadOnlyList<PreviewTab> Tabs { get { lock (_lock) return [.. _tabs]; } }

    public PreviewTab? Find(Guid id) { lock (_lock) return _tabs.Find(t => t.Id == id); }

    /// <summary>The tabs shown with this chat in front: its own and the pinned ones, in the order they opened.</summary>
    public IReadOnlyList<PreviewTab> VisibleTo(Guid? owner) { lock (_lock) return VisibleLocked(owner); }

    private List<PreviewTab> VisibleLocked(Guid? owner) => [.. _tabs.Where(t => t.Pinned || t.Owner == owner)];

    /// <summary>The tab in front for this chat: the one last opened or picked, else the first.</summary>
    public PreviewTab? SelectedFor(Guid? owner)
    {
        lock (_lock) return SelectedLocked(owner);
    }

    private PreviewTab? SelectedLocked(Guid? owner)
    {
        var visible = VisibleLocked(owner);
        var chosen = owner is { } o ? _selected.GetValueOrDefault(o) : _selectedForNoChat ?? Guid.Empty;
        return visible.Find(t => t.Id == chosen) ?? visible.FirstOrDefault();
    }

    private void SelectLocked(Guid? owner, Guid id)
    {
        if (owner is { } o) _selected[o] = id;
        else _selectedForNoChat = id;
    }

    /// <summary>Shows a target. A page reuses the page tab in front for this chat; a file fronts its own tab if it has one.
    /// The pane opens if it was collapsed.</summary>
    public PreviewTab Open(PreviewTarget target, Guid? owner, PreviewOrigin? origin = null)
    {
        origin ??= PreviewOrigin.Local;
        PreviewTab tab;
        lock (_lock)
        {
            PreviewTab? existing = null;
            if (target.Kind == PreviewKind.Url)
            {
                var front = SelectedLocked(owner);
                if (front is { Target.Kind: PreviewKind.Url }) existing = front;
            }
            else
            {
                existing = VisibleLocked(owner).Find(t => t.Target.Location == target.Location && t.Origin.Gateway == origin.Gateway && t.Target.IsFile);
            }
            if (existing is null)
            {
                tab = new PreviewTab(Guid.NewGuid(), target, owner, origin);
                _tabs.Add(tab);
            }
            else
            {
                tab = existing with { Target = target, Origin = existing.Pinned ? existing.Origin : origin, Revision = existing.Revision + 1, Missing = false };
                _tabs[_tabs.FindIndex(t => t.Id == existing.Id)] = tab;
            }
            SelectLocked(owner, tab.Id);
            _collapsed = false;
        }
        Changed?.Invoke();
        return tab;
    }

    public void Select(Guid id, Guid? owner)
    {
        lock (_lock)
        {
            if (VisibleLocked(owner).All(t => t.Id != id) || SelectedLocked(owner)?.Id == id) return;
            SelectLocked(owner, id);
        }
        Changed?.Invoke();
    }

    /// <summary>Closes a tab; the one beside it comes to the front, and the pane folds away when this chat has none left.</summary>
    public void Close(Guid id)
    {
        lock (_lock)
        {
            if (!CloseLocked([id])) return;
        }
        Changed?.Invoke();
    }

    private bool CloseLocked(IReadOnlyCollection<Guid> ids)
    {
        var closing = _tabs.Where(t => ids.Contains(t.Id)).ToList();
        if (closing.Count == 0) return false;
        // The tab beside a closed front one (the right neighbour, else the left) takes its place, as in the reference client's strip.
        var chats = _selected.Keys.Select(k => (Guid?)k).Append(null).ToList();
        foreach (var chat in chats)
        {
            var visible = VisibleLocked(chat);
            var front = SelectedLocked(chat);
            if (front is null || !ids.Contains(front.Id)) continue;
            var at = visible.FindIndex(t => t.Id == front.Id);
            var next = visible.Skip(at + 1).FirstOrDefault(t => !ids.Contains(t.Id)) ?? visible.Take(at).LastOrDefault(t => !ids.Contains(t.Id));
            if (next is not null) SelectLocked(chat, next.Id);
        }
        _tabs.RemoveAll(t => ids.Contains(t.Id));
        // Nothing left to show for the chat whose tab closed: the pane has nothing to say, so it folds away.
        if (closing.Any(t => VisibleLocked(t.Owner).Count == 0)) _collapsed = true;
        return true;
    }

    /// <summary>A chat's tab closed: what it opened (the unpinned tabs) goes with it.</summary>
    public void OwnerClosed(Guid owner)
    {
        lock (_lock)
        {
            var gone = _tabs.Where(t => t.Owner == owner && !t.Pinned).Select(t => t.Id).ToList();
            _selected.Remove(owner);
            if (gone.Count == 0) return;
            CloseLocked(gone);
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// The agent's <c>desktop_preview close</c>: no address closes every tab shown with this chat in front, otherwise the
    /// tabs showing any of the addresses given (a tab matches by its location or by what it was asked for as).
    /// </summary>
    public int CloseAgent(Guid? owner, IReadOnlyCollection<string> addresses)
    {
        int closed;
        lock (_lock)
        {
            var wanted = addresses.Select(Trim).ToHashSet(StringComparer.Ordinal);
            var match = VisibleLocked(owner)
                .Where(t => addresses.Count == 0 || wanted.Contains(Trim(t.Target.Location)) || wanted.Contains(Trim(t.Target.Source)))
                .Select(t => t.Id).ToList();
            if (match.Count == 0) return 0;
            CloseLocked(match);
            closed = match.Count;
        }
        Changed?.Invoke();
        return closed;

        static string Trim(string s) => s.Trim().TrimEnd('/');
    }

    public void SetPinned(Guid id, bool pinned) => Update(id, t => t.Pinned == pinned ? t : t with { Pinned = pinned });

    /// <summary>Loads the tab again (the reload button, or its file changed on disk).</summary>
    public void Reload(Guid id) => Update(id, t => t with { Revision = t.Revision + 1, Missing = false });

    /// <summary>The file is gone (or is back): the tab says so instead of showing what it last held.</summary>
    public void SetMissing(Guid id, bool missing) => Update(id, t => t.Missing == missing ? t : t with { Missing = missing, Revision = t.Revision + 1 });

    public void SetShowSource(Guid id, bool source) => Update(id, t => t.ShowSource == source ? t : t with { ShowSource = source });

    private void Update(Guid id, Func<PreviewTab, PreviewTab> change)
    {
        lock (_lock)
        {
            var at = _tabs.FindIndex(t => t.Id == id);
            if (at < 0) return;
            var next = change(_tabs[at]);
            if (next == _tabs[at]) return;
            _tabs[at] = next;
        }
        Changed?.Invoke();
    }

    public void SetWidth(int value)
    {
        lock (_lock)
        {
            var next = Math.Clamp(value, MinWidth, MaxWidth);
            if (next == _width) return;
            _width = next;
        }
        Changed?.Invoke();
    }

    public void ResetWidth() => SetWidth(DefaultWidth);

    public void SetCollapsed(bool value)
    {
        lock (_lock)
        {
            if (_collapsed == value) return;
            _collapsed = value;
        }
        Changed?.Invoke();
    }

    public void Toggle() => SetCollapsed(!Collapsed);
}
