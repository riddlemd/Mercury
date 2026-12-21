using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Mercury.Core.Gateway;
using Mercury.Core.Tabs;

namespace Mercury.Core.Sessions;

/// <summary>
/// A bot agent's one permanent chat as the roster reports it (<c>profiles.list</c> row's <c>canonical_session</c>):
/// <see cref="Id"/> is the registry row (root of the lineage), <see cref="ResolvedId"/> the live compression tip.
/// Identity is the title (<see cref="BotChat.Title"/>) on the profile, never an id kept by Mercury. Rules and
/// Hermes sources: <c>docs/bot-chat-protocol.md</c>.
/// </summary>
public sealed record BotChatInfo(string? Id, string? ResolvedId, string? Preview, DateTimeOffset LastActive, int MessageCount)
{
    /// <summary>The session to open: the compression tip, else the registry row.</summary>
    public string? OpenId => !string.IsNullOrEmpty(ResolvedId) ? ResolvedId : !string.IsNullOrEmpty(Id) ? Id : null;

    /// <summary>The id names this chat: its registry row or its current tip.</summary>
    public bool Has(string sessionId) => sessionId.Length > 0 && (sessionId == Id || sessionId == ResolvedId);

    /// <summary>The roster's <c>canonical_session</c> (or a <c>session.list</c> title-lookup row); null when it names no session.</summary>
    public static BotChatInfo? Parse(JsonNode? node)
    {
        if (node is not JsonObject o) return null;
        var id = Str(o, "id");
        var tip = Str(o, "resolved_id");
        if (id is null && tip is null) return null;
        return new BotChatInfo(id, tip, Str(o, "preview"),
            JsonNumber.Unix(o["last_active"] ?? o["started_at"]) ?? DateTimeOffset.UnixEpoch,
            JsonNumber.Int(o["live_message_count"] ?? o["message_count"]) ?? 0);
    }

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>().Trim() is { Length: > 0 } s ? s : null;
}

/// <summary>What the pinned first row of a bot's card shows, built from the profile's state.</summary>
public sealed partial record BotChatRow(string Gateway, string Profile, BotChatInfo? Chat)
{
    /// <summary>Second line before there is a chat: the row is still there and a click starts it.</summary>
    public const string EmptyLine = "Start the conversation";

    public string Label => BotChat.Title;

    /// <summary>The chat exists on the gateway (a click opens it instead of creating it).</summary>
    public bool Exists => Chat?.OpenId is not null;

    public SessionRef? Ref => Chat?.OpenId is { } id ? new SessionRef(Profile, id, Gateway) : null;

    /// <summary>The last message as one line (whitespace folded), or <see cref="EmptyLine"/>.</summary>
    public string Line => Chat?.Preview is { Length: > 0 } p && Whitespace().Replace(p, " ").Trim() is { Length: > 0 } one ? one : EmptyLine;

    public DateTimeOffset? LastActive => Exists && Chat!.LastActive > DateTimeOffset.UnixEpoch ? Chat.LastActive : null;

    /// <summary>A search matches the label or the last message, as it matches other chats' title or preview.</summary>
    public bool Matches(string filter) => filter.Length == 0
        || Label.Contains(filter, StringComparison.CurrentCultureIgnoreCase)
        || (Chat?.Preview?.Contains(filter, StringComparison.CurrentCultureIgnoreCase) ?? false);

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}

/// <summary>The Bot Chat's constants and the list rules around it.</summary>
public static class BotChat
{
    /// <summary>The one canonical title. <c>(profile, Title)</c> IS the bot's forever-chat.</summary>
    public const string Title = "Bot Chat";

    /// <summary>Upper bound for a per-profile <c>session.list</c> scan (Hermes desktop's <c>PROFILE_SESSION_LIST_LIMIT</c>).</summary>
    public const int ProfileSessionListLimit = 200;

    /// <summary>Full-listing bound for a gateway that ignores the exact-title filter.</summary>
    public const int LegacyFullScanLimit = 10_000;

    public static bool IsTitle(string? title) => title?.Trim() == Title;

    /// <summary>
    /// What a tab shows for a chat. Every bot's chat has the same title, so a Bot Chat tab is named by its agent
    /// (the title stays <see cref="Title"/>: it is the chat's identity). Other chats keep their own title.
    /// </summary>
    public static string TabLabel(string title, string? agentLabel) =>
        IsTitle(title) && agentLabel?.Trim() is { Length: > 0 } agent ? agent : title;

    /// <summary>The tab's tooltip and its window's title: the agent's name with "Bot Chat" for a Bot Chat, else the title.</summary>
    public static string TabTooltip(string title, string? agentLabel) =>
        IsTitle(title) && agentLabel?.Trim() is { Length: > 0 } agent ? $"{agent} · {Title}" : title;

    /// <summary>The row IS the Bot Chat (by title, or by the roster's registry/tip id): it belongs on the pinned row, not in the list.</summary>
    public static bool IsBotChatRow(SessionRow row, BotChatInfo? known) => IsTitle(row.Title) || (known?.Has(row.Id) ?? false);

    /// <summary>The pinned row for a profile, or null when the profile is not flagged as a bot (every listed agent is, as in Hermes desktop).</summary>
    public static BotChatRow? RowFor(ProfileSessions state, string gateway) =>
        state.Profile.IsBot ? new BotChatRow(gateway, state.Profile.Name, state.Profile.BotChat) : null;

    /// <summary>A profile's state with the Bot Chat taken out of its lists (never twice: once pinned, once in the list).</summary>
    public static ProfileSessions WithoutBotChat(ProfileSessions state)
    {
        if (!state.Profile.IsBot) return state;
        var known = state.Profile.BotChat;
        if (!state.Rows.Any(r => IsBotChatRow(r, known)) && !state.Sourced.Any(r => IsBotChatRow(r, known))) return state;
        return state with
        {
            Rows = [.. state.Rows.Where(r => !IsBotChatRow(r, known))],
            Sourced = [.. state.Sourced.Where(r => !IsBotChatRow(r, known))],
        };
    }
}

/// <summary>The Bot Chat's open or create failed in a way the person should read; nothing was created.</summary>
public sealed class BotChatException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A resolved Bot Chat: the session to open, the registry row naming it, and whether this call made it.</summary>
public sealed record BotChatOpen(SessionRef Ref, string RegistryId, bool Created);

/// <summary>
/// The Bot Chat's identity lookup and creation on one machine's gateway, as Hermes desktop does them
/// (<c>canonical-chat.ts</c>): look the profile's session titled exactly <see cref="BotChat.Title"/> up by title,
/// create it only when absent, adopt the winner when another writer took the title first. Fails closed: a lookup
/// that cannot be completed throws, it never reads as "no Bot Chat" (that is how a forever-chat gets forked).
/// </summary>
public sealed class BotChatClient(IGatewayRpc rpc, string gateway = GatewayRegistry.LocalId)
{
    private readonly ConcurrentDictionary<string, Task<BotChatOpen>> _creations = new();

    /// <summary>Opens the bot's chat, creating it when the registry has none. One flight per profile: a second click joins it.</summary>
    public Task<BotChatOpen> EnsureAsync(string profile, BotChatInfo? hint, CancellationToken ct = default)
    {
        var flight = _creations.GetOrAdd(profile, _ => RunAsync(profile, hint, ct));
        _ = flight.ContinueWith(_ => _creations.TryRemove(new KeyValuePair<string, Task<BotChatOpen>>(profile, flight)),
            TaskScheduler.Default);
        return flight;
    }

    private async Task<BotChatOpen> RunAsync(string profile, BotChatInfo? hint, CancellationToken ct)
    {
        await Task.Yield();
        var lookup = await LookupAsync(profile, hint, ct).ConfigureAwait(false);
        if (lookup.Chat is { OpenId: not null } found) return Adopt(profile, found, created: false);

        var create = new JsonObject
        {
            ["title"] = BotChat.Title, ["hidden"] = true, ["follow_profile_config"] = true,
            ["request_id"] = Guid.NewGuid().ToString(),
        };
        var snapshot = await rpc.RequestAsync("session.create", Scoped(profile, create), ct: ct).ConfigureAwait(false);
        var runtime = Str(snapshot, "session_id");
        var stored = Str(snapshot, "stored_session_id");
        if (runtime is null) throw new BotChatException($"Could not create {profile}'s Bot Chat: the gateway returned no session.");
        try
        {
            // Materialises the lazy row and takes the title before anything else can.
            await rpc.RequestAsync("session.title", new JsonObject { ["session_id"] = runtime, ["title"] = BotChat.Title }, ct: ct).ConfigureAwait(false);
        }
        catch (GatewayRpcException e) when (e.Message.Contains("already in use", StringComparison.OrdinalIgnoreCase))
        {
            // Someone else won the title between our lookup and this write: adopt theirs, abandon the empty one.
            return Adopt(profile, await WinnerAsync(profile, hint, e.Message, ct).ConfigureAwait(false), created: false);
        }
        catch (GatewayRpcException e) when (e.UnknownMethod)
        {
            // `hermes serve`'s session authority has no session.title; its session.create already wrote the title. Proceed
            // only once the created row reads back live under the canonical title (UNIQUE(title) then proves it is ours).
            var created = stored ?? runtime;
            if (!await IsLiveBotChatAsync(profile, created, ct).ConfigureAwait(false))
                throw new BotChatException($"Could not name {profile}'s new Bot Chat ({e.Reason}); nothing was started.", e);
        }
        catch (GatewayRpcException e)
        {
            throw new BotChatException($"Could not name {profile}'s new Bot Chat ({e.Reason}); nothing was started.", e);
        }
        // The title write itself succeeded, so UNIQUE(title) proves the registry had none, even when the listing could not show it all.
        var id = stored ?? runtime;
        return new BotChatOpen(new SessionRef(profile, id, gateway), id, Created: true);
    }

    private BotChatOpen Adopt(string profile, BotChatInfo chat, bool created) =>
        new(new SessionRef(profile, chat.OpenId!, gateway), chat.Id ?? chat.OpenId!, created);

    /// <summary>The chat that beat our create to the title: the registry lookup first, then the holder the gateway's own message names.</summary>
    private async Task<BotChatInfo> WinnerAsync(string profile, BotChatInfo? hint, string conflict, CancellationToken ct)
    {
        var again = await LookupAsync(profile, hint, ct).ConfigureAwait(false);
        if (again.Chat is { OpenId: not null } winner) return winner;
        var holder = Regex.Match(conflict, @"already in use by session\s+([^\s'"".,;]+)", RegexOptions.IgnoreCase).Groups[1].Value;
        if (holder.Length > 0 && await IsLiveBotChatAsync(profile, holder, ct).ConfigureAwait(false))
            return new BotChatInfo(holder, null, null, DateTimeOffset.UnixEpoch, 0);
        throw ConfirmFailed(profile);
    }

    /// <summary>The registry row for the profile, found by exact title (hidden rows included).</summary>
    public async Task<BotChatInfo?> FindAsync(string profile, BotChatInfo? hint = null, CancellationToken ct = default) =>
        (await LookupAsync(profile, hint, ct).ConfigureAwait(false)).Chat;

    private sealed record Lookup(BotChatInfo? Chat, bool AbsenceProven);

    private async Task<Lookup> LookupAsync(string profile, BotChatInfo? hint, CancellationToken ct)
    {
        var rows = await ListAsync(profile, BotChat.ProfileSessionListLimit, withTitle: true, ct).ConfigureAwait(false);
        if (rows.FirstOrDefault(IsRegistryRow) is { } match) return new Lookup(ToInfo(match), true);
        // An exact-title reply holds only the canonical row, so a NON-matching row proves the gateway ignored the filter
        // and answered with its recency window. A miss in the full listing still proves nothing.
        var titleIgnored = rows.Count > 0;
        if (titleIgnored)
        {
            var all = await ListAsync(profile, BotChat.LegacyFullScanLimit, withTitle: false, ct).ConfigureAwait(false);
            if (all.FirstOrDefault(IsRegistryRow) is { } legacy) return new Lookup(ToInfo(legacy), true);
        }
        // An empty answer can be a lie from a backend mid-restart: the roster's id is the last positive confirmation.
        if (hint?.Id is { } hinted && await IsLiveBotChatAsync(profile, hinted, ct).ConfigureAwait(false))
            return new Lookup(hint, !titleIgnored);
        return new Lookup(null, !titleIgnored);
    }

    private async Task<List<JsonObject>> ListAsync(string profile, int limit, bool withTitle, CancellationToken ct)
    {
        var p = new JsonObject { ["limit"] = limit, ["include_hidden"] = true };
        if (withTitle) p["title"] = BotChat.Title;
        try
        {
            var result = await rpc.RequestAsync("session.list", Scoped(profile, p), ct: ct).ConfigureAwait(false);
            return [.. (result?["sessions"] as JsonArray ?? []).OfType<JsonObject>()];
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or TimeoutException)
        {
            throw new BotChatException($"Could not check {profile}'s Bot Chat registry ({e.Message}); not starting a new chat.", e);
        }
    }

    private static bool IsRegistryRow(JsonObject row)
    {
        var root = (Str(row, "root_title") ?? "").Trim();
        var title = (Str(row, "title") ?? "").Trim();
        return root == BotChat.Title || (root.Length == 0 && title == BotChat.Title);
    }

    private static BotChatInfo? ToInfo(JsonObject row) => BotChatInfo.Parse(row);

    /// <summary>Is this id a live (not archived) session titled <see cref="BotChat.Title"/>? A missing id is a definite no; any other failure throws.</summary>
    private async Task<bool> IsLiveBotChatAsync(string profile, string sessionId, CancellationToken ct)
    {
        try
        {
            var info = await rpc.RequestAsync("session.info", Scoped(profile, new JsonObject { ["session_id"] = sessionId }), ct: ct).ConfigureAwait(false);
            return info is JsonObject o && o["archived"]?.GetValueKind() != JsonValueKind.True && BotChat.IsTitle(Str(o, "title"));
        }
        catch (GatewayRpcException e) when (IsMissing(e))
        {
            return false;
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or TimeoutException)
        {
            throw ConfirmFailed(profile, e);
        }
    }

    private static bool IsMissing(GatewayRpcException e) =>
        e.ErrorData?["reason"]?.ToString() == "not_found"
        || Regex.IsMatch(e.Reason, @"^(?:4001\s*[:,-]?\s*)?(?:not_found|session not found)[.!]?$", RegexOptions.IgnoreCase);

    private static BotChatException ConfirmFailed(string profile, Exception? inner = null) =>
        new($"Could not confirm {profile}'s Bot Chat registry; not starting a new chat.", inner);

    private static JsonObject Scoped(string profile, JsonObject p)
    {
        if (profile != SessionActions.LaunchProfile) p["profile"] = profile;
        return p;
    }

    private static string? Str(JsonNode? o, string key) =>
        o?[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}

/// <summary>
/// Opens a bot's Bot Chat in a tab: one tab per bot, never duplicated; a tab titled Bot Chat left on an older
/// compression segment is re-pointed to the tip instead of leaving two. The chat is created on the first click when
/// the registry has none (<see cref="BotChatClient"/>).
/// </summary>
public sealed class BotChatOpener(BotChatClient client, TabStore tabs, Func<SessionRef, bool> tryFocusWindow, Func<Guid, Task> reload)
{
    /// <summary>The tab now showing the bot's chat; null when its own window took the focus.</summary>
    public async Task<ChatTab?> OpenAsync(string gateway, string profile, BotChatInfo? hint, CancellationToken ct = default, bool activate = true)
    {
        // An open tab on the current tip needs no round-trip.
        if (hint?.OpenId is { } tip && tabs.FindBySession(new SessionRef(profile, tip, gateway)) is { } open && BotChat.IsTitle(open.Title))
        {
            if (activate) tabs.Activate(open.Id);
            return open;
        }
        var chat = await client.EnsureAsync(profile, hint, ct).ConfigureAwait(false);
        if (tryFocusWindow(chat.Ref)) return null;
        var (tab, repointed) = tabs.FrontBotChat(gateway, profile, chat.Ref, BotChat.Title, activate);
        if (repointed) await reload(tab.Id).ConfigureAwait(false);
        return tab;
    }

    /// <summary>Retires the bot's chat and opens a fresh one, which starts from the agent's current instructions. Archiving is what
    /// retires it (Hermes clears the canonical title in the same write), so the lookup after it finds none and creates; an open
    /// Bot Chat tab moves to the new chat.</summary>
    public async Task<ChatTab?> StartOverAsync(string gateway, string profile, Func<Task> archive, CancellationToken ct = default)
    {
        await archive().ConfigureAwait(false);
        return await OpenAsync(gateway, profile, null, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Whether a bot's Bot Chat has news the person has not seen. The hidden chat has no read watermark in the chats list, so
/// this run keeps its own: the first sight of a bot's chat sets what was seen, activity after that is unread until the chat
/// is on screen. Only what happens while Mercury runs counts (a launch never starts with every bot unread).
/// </summary>
public sealed class BotChatWatch
{
    private readonly Dictionary<(string Gateway, string Profile), DateTimeOffset> _seen = [];
    private readonly Lock _lock = new();

    /// <summary>True when the chat was active after the person last had it open. <paramref name="viewing"/>: its tab is the one shown.</summary>
    public bool IsUnread(BotChatRow row, bool viewing)
    {
        if (row.LastActive is not { } active) return false;
        lock (_lock)
        {
            var key = (row.Gateway, row.Profile);
            if (viewing || !_seen.TryGetValue(key, out var seen))
            {
                _seen[key] = active;
                return false;
            }
            return active > seen;
        }
    }
}
