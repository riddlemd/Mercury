using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mercury.Core.Gateway;

namespace Mercury.Core.Sessions;

/// <summary>One live delegated child on <c>subagent.roster</c>: its goal (a preview) and status; a queued one has no start time.</summary>
public sealed record LiveTask(string Id, string Goal, string Status, DateTimeOffset? StartedAt);

/// <summary>What a stored chat still has running off its own turn: delegated children and background processes.</summary>
public sealed record LiveWork(int Subagents, int Background, ImmutableArray<LiveTask> Tasks)
{
    public int Count => Subagents + Background;

    /// <summary>The badge's tooltip: how many of each, then every task's goal.</summary>
    public string Tooltip
    {
        get
        {
            var text = new StringBuilder();
            if (Subagents > 0) text.Append(Subagents == 1 ? "1 subagent working" : $"{Subagents} subagents working");
            if (Background > 0)
            {
                if (text.Length > 0) text.Append(", ");
                text.Append(Background == 1 ? "1 background process" : $"{Background} background processes");
            }
            foreach (var task in Tasks)
                text.Append('\n').Append("• ").Append(task.Goal.Length > 0 ? task.Goal : "(no goal)")
                    .Append(task.Status is "running" or "" ? "" : $" ({task.Status})");
            return text.ToString();
        }
    }

    public bool SameAs(LiveWork? other) =>
        other is not null && other.Subagents == Subagents && other.Background == Background && other.Tasks.SequenceEqual(Tasks);
}

/// <summary>
/// Which of a machine's stored chats still have live subagents or background processes, whether or not they are open
/// (<c>subagent.roster {profile}</c>, asked once per agent; it needs no attached session). The chats panel badges those
/// rows. It is read when the chats list is (connecting, <c>sessions.changed</c>, an open chat's off-turn work changing),
/// never on a fast timer; an open chat's own <see cref="Chat.SubagentTracker"/> is unaffected. A gateway that predates
/// the method (-32601) is not asked again on that connection.
/// </summary>
public sealed class SubagentRoster
{
    private static readonly ImmutableDictionary<string, LiveWork> None = ImmutableDictionary<string, LiveWork>.Empty;

    private readonly Lock _lock = new();
    private ImmutableDictionary<string, ImmutableDictionary<string, LiveWork>> _byProfile = ImmutableDictionary<string, ImmutableDictionary<string, LiveWork>>.Empty;
    private IGatewayRpc? _rpc;
    private bool _unsupported;

    /// <summary>Raised when any chat's live work changed (not on a read that found the same).</summary>
    public event Action? Changed;

    /// <summary>The agent's chats with live work, by session id. The same object until something in it changes, so a card
    /// can skip its render on an unchanged one.</summary>
    public IReadOnlyDictionary<string, LiveWork> For(string profile)
    {
        lock (_lock) return _byProfile.GetValueOrDefault(profile) ?? None;
    }

    /// <summary>Some chat on the machine has live work (the status poll re-reads the roster only then, so a badge clears).</summary>
    public bool Any { get { lock (_lock) return _byProfile.Values.Any(p => p.Count > 0); } }

    /// <summary>When the roster was last read.</summary>
    public DateTimeOffset LastRead { get; private set; }

    /// <summary>The gateway predates <c>subagent.roster</c> on the current connection.</summary>
    public bool Unsupported { get { lock (_lock) return _unsupported; } }

    /// <summary>Reads each agent's roster on <paramref name="rpc"/>. A failed read keeps that agent's last answer.</summary>
    public async Task RefreshAsync(IGatewayRpc rpc, IEnumerable<string> profiles, CancellationToken ct = default)
    {
        var names = profiles.Distinct().ToList();
        bool changed;
        lock (_lock)
        {
            if (!ReferenceEquals(_rpc, rpc))
            {
                // Another connection may be another Hermes: what the last one said no longer holds.
                _rpc = rpc;
                _unsupported = false;
            }
            if (_unsupported) return;
        }
        var read = new Dictionary<string, ImmutableDictionary<string, LiveWork>>();
        foreach (var profile in names)
        {
            var p = new JsonObject();
            // Only the launch profile omits the selector, as every other call does.
            if (profile != SessionActions.LaunchProfile) p["profile"] = profile;
            try
            {
                read[profile] = Parse(await rpc.RequestAsync("subagent.roster", p, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false));
            }
            catch (GatewayRpcException e) when (e.UnknownMethod)
            {
                lock (_lock)
                {
                    if (!ReferenceEquals(_rpc, rpc)) return;
                    _unsupported = true;
                    changed = !_byProfile.IsEmpty;
                    _byProfile = _byProfile.Clear();
                }
                if (changed) Changed?.Invoke();
                return;
            }
            catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException) { }
        }
        lock (_lock)
        {
            if (!ReferenceEquals(_rpc, rpc)) return;
            LastRead = DateTimeOffset.UtcNow;
            var next = ImmutableDictionary.CreateBuilder<string, ImmutableDictionary<string, LiveWork>>();
            changed = false;
            foreach (var profile in names)
            {
                var old = _byProfile.GetValueOrDefault(profile) ?? None;
                var now = read.GetValueOrDefault(profile) ?? old;
                // An unchanged agent keeps its old object, so only cards whose chats changed render again.
                if (Same(old, now)) now = old;
                else changed = true;
                if (now.Count > 0) next[profile] = now;
            }
            // An agent no longer listed takes its badges with it.
            changed |= _byProfile.Keys.Any(k => !names.Contains(k) && _byProfile[k].Count > 0);
            _byProfile = next.ToImmutable();
        }
        if (changed) Changed?.Invoke();
    }

    private static bool Same(ImmutableDictionary<string, LiveWork> a, ImmutableDictionary<string, LiveWork> b) =>
        a.Count == b.Count && a.All(kv => kv.Value.SameAs(b.GetValueOrDefault(kv.Key)));

    /// <summary>A <c>subagent.roster</c> answer: each session with live work, by id. Rows with nothing running are dropped.</summary>
    internal static ImmutableDictionary<string, LiveWork> Parse(JsonNode? answer)
    {
        var rows = ImmutableDictionary.CreateBuilder<string, LiveWork>();
        foreach (var node in answer?["sessions"] as JsonArray ?? [])
        {
            if (node is not JsonObject row || Str(row["session_id"]) is not { Length: > 0 } id) continue;
            var tasks = ImmutableArray.CreateBuilder<LiveTask>();
            foreach (var t in row["tasks"] as JsonArray ?? [])
            {
                if (t is not JsonObject task) continue;
                var started = JsonNumber.Read(task["started_at"]) > 0 ? JsonNumber.Unix(task["started_at"]) : null;
                tasks.Add(new LiveTask(Str(task["subagent_id"]) ?? "", (Str(task["goal"]) ?? "").Trim(), Str(task["status"]) ?? "", started));
            }
            var work = new LiveWork(JsonNumber.Int(row["subagents"]) ?? tasks.Count, JsonNumber.Int(row["background"]) ?? 0, tasks.ToImmutable());
            if (work.Count > 0) rows[id] = work;
        }
        return rows.ToImmutable();
    }

    private static string? Str(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
}
