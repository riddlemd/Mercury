using Mercury.Core.Peers;

namespace Mercury.Core.Sessions;

/// <summary>
/// Gives every agent a Bot Chat when a machine's roster is read, through <see cref="BotChatClient"/> (the same lookup-then-create
/// the "Start the conversation" row uses; <c>docs/bot-chat-protocol.md</c>). Creation only: no prompt is sent, so no turn starts.
/// An agent is tried once per machine per run, even when that fails, so a broken machine is not hit again on every refresh; the
/// click on the pinned row stays the way to retry. The roster's <c>canonical_session</c> can be missing while a Bot Chat exists, so
/// the client's title lookup decides, never the roster alone.
/// </summary>
public sealed class BotChatDefaults(Action<string, string>? log = null)
{
    private readonly Action<string, string> _log = log ?? PeerLog.Write;
    private readonly HashSet<(string Machine, string Profile)> _tried = [];
    private readonly Lock _lock = new();

    /// <summary>Makes the Bot Chat of every bot in <paramref name="roster"/> that the roster shows none for and this run has not tried.</summary>
    public async Task EnsureAsync(string machineId, string machineLabel, IReadOnlyList<ProfileInfo> roster, BotChatClient client, CancellationToken ct = default)
    {
        foreach (var agent in roster)
        {
            if (!agent.IsBot || agent.BotChat?.OpenId is not null) continue;
            // Marked before the first await: an overlapping read of the same roster must not start a second create.
            lock (_lock) if (!_tried.Add((machineId, agent.Name))) continue;
            try
            {
                var open = await client.EnsureAsync(agent.Name, null, ct).ConfigureAwait(false);
                _log(machineLabel, $"bot-chat {agent.Name} {(open.Created ? "Created" : "Exists")}");
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log(machineLabel, $"bot-chat {agent.Name} Failed {OneLine(e)}");
            }
        }
    }

    private static string OneLine(Exception e) => e is OperationCanceledException ? "the machine didn't answer in time" : e.Message.ReplaceLineEndings(" ");
}
