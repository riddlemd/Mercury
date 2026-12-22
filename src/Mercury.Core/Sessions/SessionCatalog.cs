using System.Collections.Immutable;

namespace Mercury.Core.Sessions;

/// <summary>What the panel renders for one profile. Immutable: a changed profile is a new instance, so the UI can
/// skip re-rendering every profile whose state reference did not move.</summary>
public sealed record ProfileSessions(
    ProfileInfo Profile,
    ImmutableArray<SessionRow> Rows,
    ImmutableDictionary<string, SessionStatus> Status,
    int Limit,
    bool Truncated,
    int? Total,
    bool Loaded,
    string? Error)
{
    public SessionStatus StatusOf(string sessionId) => Status.GetValueOrDefault(sessionId);

    /// <summary>The profile's messaging and automation chats (the sidebar's cron and messaging slices), shown in
    /// source groups under its own chats; never counted in <see cref="Count"/>, as the reference's header counts recents.</summary>
    public ImmutableArray<SessionRow> Sourced { get; init; } = [];

    /// <summary>The messaging / cron slice was full when last read (a group's count then reads "100+").</summary>
    public bool MessagingCapped { get; init; }
    public bool CronCapped { get; init; }

    /// <summary>The count a source group's header shows: its rows, with "+" when its slice came back full.</summary>
    public string GroupCount(SourceGroup group)
    {
        // Cron rows come from the cron slice; webhooks ride the messaging slice with the platforms.
        var capped = group.Id == ChatSources.Automations ? CronCapped : MessagingCapped;
        return capped ? $"{group.Rows.Length}+" : $"{group.Rows.Length}";
    }

    /// <summary>The row with this id in either list.</summary>
    public SessionRow? FindRow(string sessionId) =>
        Rows.FirstOrDefault(r => r.Id == sessionId) ?? Sourced.FirstOrDefault(r => r.Id == sessionId);

    /// <summary>
    /// The size the card shows. A complete list counts itself; the gateway's total also counts hidden chats the
    /// list never returns (a card read "16" over an empty list), so it stands in only while the list is paged.
    /// </summary>
    public int? Count => Loaded && !Truncated ? Rows.Length : Total;

    public int WorkingCount => Status.Values.Count(s => s != SessionStatus.Idle);
}

/// <summary>
/// The chats panel's data: every profile on this device and its recent sessions, kept current from change events
/// without refetching everything. Refreshes are per profile, coalesced (a burst of change events costs one fetch),
/// never run twice at once for a profile, and ask with the last ETag so an unchanged profile costs a 304.
/// </summary>
public sealed class SessionCatalog : IAsyncDisposable
{
    public const int PageSize = 20;

    private readonly ISessionSource _source;
    private readonly TimeSpan _debounce;
    private readonly Lock _lock = new();
    private ImmutableArray<ProfileSessions> _profiles = [];
    private readonly Dictionary<string, string?> _etags = [];
    private readonly Dictionary<string, Task> _running = [];
    private readonly HashSet<string> _dirty = [];
    private readonly CancellationTokenSource _stop = new();

    public SessionCatalog(ISessionSource source, TimeSpan? debounce = null)
    {
        _source = source;
        _debounce = debounce ?? TimeSpan.FromMilliseconds(250);
    }

    /// <summary>Raised after any profile's state changed; read <see cref="Profiles"/> for the new state.</summary>
    public event Action? Changed;

    public ImmutableArray<ProfileSessions> Profiles { get { lock (_lock) return _profiles; } }

    public ProfileSessions? Find(string profile) => Profiles.FirstOrDefault(p => p.Profile.Name == profile);

    public SessionRow? FindRow(string profile, string sessionId) => Find(profile)?.FindRow(sessionId);

    /// <summary>Lists the profiles, then loads every profile's first page in parallel.</summary>
    public async Task LoadAsync(CancellationToken ct = default)
    {
        var profiles = await _source.ListProfilesAsync(ct).ConfigureAwait(false);
        lock (_lock)
        {
            var old = _profiles.ToDictionary(p => p.Profile.Name);
            _profiles = [.. profiles.Select(p => old.TryGetValue(p.Name, out var kept)
                ? kept with { Profile = p }
                : new ProfileSessions(p, [], ImmutableDictionary<string, SessionStatus>.Empty, PageSize, false, null, false, null))];
        }
        Changed?.Invoke();
        await Task.WhenAll(profiles.Select(p => RefreshNowAsync(p.Name))).ConfigureAwait(false);
    }

    /// <summary>A <c>sessions.changed</c> event: refresh those profiles (all when <paramref name="profiles"/> is empty).</summary>
    public void OnSessionsChanged(IReadOnlyCollection<string> profiles)
    {
        var names = profiles.Count > 0 ? profiles : [.. Profiles.Select(p => p.Profile.Name)];
        foreach (var name in names) RequestRefresh(name);
    }

    /// <summary>Shows <see cref="PageSize"/> more of the profile's sessions.</summary>
    public Task LoadMoreAsync(string profile)
    {
        if (!Update(profile, p => p with { Limit = p.Limit + PageSize })) return Task.CompletedTask;
        lock (_lock) _etags.Remove(profile); // A larger window is a different answer even if nothing changed.
        return RefreshNowAsync(profile);
    }

    /// <summary>
    /// Re-reads the roster for what changes under a card without a chats change: each bot's Bot Chat (its last message,
    /// activity, tip after a compaction), its agent label and colour, and agents created or deleted elsewhere (the CLI,
    /// another client), which no chats event announces. Kept cards keep their rows; a new card loads its first page.
    /// A bot's Bot Chat leaves the lists the moment the roster names it.
    /// </summary>
    public async Task RefreshRosterAsync(CancellationToken ct = default)
    {
        var fresh = await _source.ListProfilesAsync(ct).ConfigureAwait(false);
        List<string> added;
        bool membership;
        lock (_lock)
        {
            var known = _profiles.Select(p => p.Profile.Name).ToHashSet();
            added = [.. fresh.Where(p => !known.Contains(p.Name)).Select(p => p.Name)];
            membership = added.Count > 0 || known.Count != fresh.Count;
            if (membership)
            {
                var old = _profiles.ToDictionary(p => p.Profile.Name);
                _profiles = [.. fresh.Select(p => old.TryGetValue(p.Name, out var kept)
                    ? (kept.Profile == p ? kept : BotChat.WithoutBotChat(kept with { Profile = p }))
                    : new ProfileSessions(p, [], ImmutableDictionary<string, SessionStatus>.Empty, PageSize, false, null, false, null))];
            }
        }
        if (membership)
        {
            Changed?.Invoke();
            await Task.WhenAll(added.Select(RefreshNowAsync)).ConfigureAwait(false);
            return;
        }
        foreach (var p in fresh)
            Update(p.Name, s => s.Profile == p ? s : BotChat.WithoutBotChat(s with { Profile = p }));
    }

    /// <summary>Re-reads every profile's live status (a poll; change events cover row changes).</summary>
    public async Task RefreshStatusAsync(CancellationToken ct = default)
    {
        if (_stop.IsCancellationRequested) return;
        // Disposing the catalog ends a poll in flight, like it ends a fetch.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        await Task.WhenAll(Profiles.Select(async p =>
        {
            try
            {
                var status = await _source.ActiveAsync(p.Profile, linked.Token).ConfigureAwait(false);
                Update(p.Profile.Name, s => SameStatus(s.Status, status) ? s : s with { Status = status.ToImmutableDictionary() });
            }
            // An HTTP timeout is also an OperationCanceledException: only the caller's or the catalog's own stop propagates.
            catch (Exception e) when (e is not OperationCanceledException || !linked.IsCancellationRequested) { } // The next poll retries; rows stay as they are.
        })).ConfigureAwait(false);
    }

    /// <summary>Completes when no refresh is pending or running (tests and the self-check wait on it).</summary>
    public async Task WhenIdleAsync()
    {
        while (true)
        {
            Task[] running;
            lock (_lock) running = [.. _running.Values];
            if (running.Length == 0) return;
            await Task.WhenAll(running).ConfigureAwait(false);
        }
    }

    private void RequestRefresh(string profile)
    {
        lock (_lock)
        {
            if (_running.ContainsKey(profile)) { _dirty.Add(profile); return; }
            _running[profile] = RunRefreshAsync(profile, _debounce);
        }
    }

    private Task RefreshNowAsync(string profile)
    {
        lock (_lock)
        {
            if (_running.TryGetValue(profile, out var running)) { _dirty.Add(profile); return running; }
            return _running[profile] = RunRefreshAsync(profile, TimeSpan.Zero);
        }
    }

    /// <summary>Fetches until no change arrived meanwhile: events during a fetch cost one more fetch, not one each.</summary>
    private async Task RunRefreshAsync(string profile, TimeSpan delay)
    {
        await Task.Yield();
        try
        {
            if (delay > TimeSpan.Zero) await Task.Delay(delay, _stop.Token).ConfigureAwait(false);
            while (true)
            {
                lock (_lock) _dirty.Remove(profile);
                await FetchAsync(profile).ConfigureAwait(false);
                lock (_lock)
                {
                    if (!_dirty.Contains(profile)) { _running.Remove(profile); return; }
                }
            }
        }
        catch (OperationCanceledException)
        {
            lock (_lock) _running.Remove(profile);
        }
    }

    private async Task FetchAsync(string profile)
    {
        var state = Find(profile);
        if (state is null) return;
        string? etag;
        lock (_lock) etag = _etags.GetValueOrDefault(profile);
        try
        {
            var page = await _source.ListSessionsAsync(state.Profile, state.Limit, etag, _stop.Token).ConfigureAwait(false);
            IReadOnlyDictionary<string, SessionStatus>? status = null;
            try { status = await _source.ActiveAsync(state.Profile, _stop.Token).ConfigureAwait(false); }
            catch (Exception) when (!_stop.IsCancellationRequested) { }
            lock (_lock) _etags[profile] = page.ETag;
            Update(profile, s =>
            {
                var next = page.NotModified ? s with { Loaded = true, Error = null }
                    : s with { Rows = Merge(s.Rows, Listed(page.Rows, s)), Sourced = Merge(s.Sourced, Listed(page.Sourced, s)), MessagingCapped = page.MessagingCapped, CronCapped = page.CronCapped, Truncated = page.Truncated, Total = page.Total, Loaded = true, Error = null };
                if (status is not null && !SameStatus(next.Status, status)) next = next with { Status = status.ToImmutableDictionary() };
                return next;
            });
        }
        // An HTTP timeout is also an OperationCanceledException: only the catalog's own stop ends the refresh quietly,
        // and any other failure is caught even while stopping, or it escapes DisposeAsync.
        catch (Exception e) when (e is not OperationCanceledException || !_stop.IsCancellationRequested)
        {
            // Keep the rows already shown: a failed refresh must not blank the panel.
            Update(profile, s => s with { Loaded = true, Error = e is OperationCanceledException ? "the machine didn't answer in time" : e.Message });
        }
    }

    // The Bot Chat has its own pinned row on the card: it is never also a row of the list (hidden by the gateway already; this
    // is the guard for a gateway that lists it, and for the tip a compaction rotated to).
    private static IReadOnlyList<SessionRow> Listed(IReadOnlyList<SessionRow> rows, ProfileSessions s) =>
        s.Profile.IsBot ? [.. rows.Where(r => !BotChat.IsBotChatRow(r, s.Profile.BotChat))] : rows;

    /// <summary>The new rows, reusing the old instance of every row that did not change, so its view skips a render.</summary>
    private static ImmutableArray<SessionRow> Merge(ImmutableArray<SessionRow> old, IReadOnlyList<SessionRow> fresh)
    {
        if (old.Length == fresh.Count && old.Zip(fresh).All(p => p.First == p.Second)) return old;
        var previous = old.ToDictionary(r => r.Id);
        return [.. fresh.Select(r => previous.TryGetValue(r.Id, out var kept) && kept == r ? kept : r)];
    }

    private static bool SameStatus(IReadOnlyDictionary<string, SessionStatus> a, IReadOnlyDictionary<string, SessionStatus> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    private bool Update(string profile, Func<ProfileSessions, ProfileSessions> change)
    {
        bool changed;
        lock (_lock)
        {
            var index = _profiles.IndexOf(_profiles.FirstOrDefault(p => p.Profile.Name == profile)!);
            if (index < 0) return false;
            var next = change(_profiles[index]);
            changed = !ReferenceEquals(next, _profiles[index]) && next != _profiles[index];
            if (changed) _profiles = _profiles.SetItem(index, next);
        }
        if (changed) Changed?.Invoke();
        return changed;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await WhenIdleAsync().ConfigureAwait(false);
        _stop.Dispose();
    }
}
