using Mercury.Core.Peers;
using Mercury.Core.Tabs;

namespace Mercury.Core.Agents.Folders;

/// <summary>
/// Keeps chat folders in step with what happens elsewhere: "New chat here" opens a tab that has no chat yet, so the folder is remembered
/// by tab id and the chat goes in once its session id exists (a tab closed first, or a folder deleted meanwhile, leaves it loose); a
/// renamed agent keeps its folders; a deleted one's go.
/// </summary>
public sealed class ChatFolderFollow : IDisposable
{
    private sealed record Pending(string Gateway, string Profile, string FolderId);

    private readonly TabStore _tabs;
    private readonly ChatFolderStore _store;
    private readonly AgentsPageState? _page;
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, Pending> _pending = [];
    private readonly List<Task> _running = [];

    public ChatFolderFollow(TabStore tabs, ChatFolderStore store, AgentsPageState? page = null)
    {
        (_tabs, _store, _page) = (tabs, store, page);
        tabs.Changed += OnTabs;
        if (page is null) return;
        page.Renamed += OnRenamed;
        page.Deleted += OnDeleted;
    }

    /// <summary>The new chat in tab <paramref name="tabId"/> belongs in the folder once it has a session.</summary>
    public void Expect(Guid tabId, string gateway, string profile, string folderId)
    {
        lock (_lock) _pending[tabId] = new Pending(gateway, profile, folderId);
        OnTabs();
    }

    private void OnTabs()
    {
        var tabs = _tabs.Tabs.ToDictionary(t => t.Id);
        List<(Pending Where, string Session)> due = [];
        lock (_lock)
        {
            foreach (var (id, where) in _pending.ToList())
            {
                if (!tabs.TryGetValue(id, out var tab)) { _pending.Remove(id); continue; }
                if (tab.Session is not { } session) continue;
                _pending.Remove(id);
                due.Add((where, session.SessionId));
            }
        }
        foreach (var (where, session) in due)
            Track(Log(_store.MoveAsync(where.Gateway, where.Profile, session, where.FolderId), "put a new chat in its folder"));
    }

    private void OnRenamed(string gateway, string from, string to) => Track(Log(_store.AgentRenamedAsync(gateway, from, to), "follow an agent's rename"));

    private void OnDeleted(string gateway, string profile) => Track(Log(_store.AgentDeletedAsync(gateway, profile), "drop a deleted agent's folders"));

    private static async Task Log(Task<string?> work, string what)
    {
        if (await work.ConfigureAwait(false) is { } error) PeerLog.Write("chat-folders", $"couldn't {what}: {error}");
    }

    private void Track(Task task)
    {
        lock (_lock) { _running.RemoveAll(t => t.IsCompleted); _running.Add(task); }
    }

    /// <summary>Waits for the changes started so far (tests and shutdown).</summary>
    public Task WhenIdleAsync()
    {
        lock (_lock) return Task.WhenAll(_running.ToArray());
    }

    public void Dispose()
    {
        _tabs.Changed -= OnTabs;
        if (_page is null) return;
        _page.Renamed -= OnRenamed;
        _page.Deleted -= OnDeleted;
    }
}
