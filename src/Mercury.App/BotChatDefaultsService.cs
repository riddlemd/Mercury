using Mercury.Core.Gateway;
using Mercury.Core.Peers;
using Mercury.Core.Sessions;

namespace Mercury.App;

/// <summary>
/// Gives every agent on every connected machine a Bot Chat (<see cref="BotChatDefaults"/>): a pass runs when a machine connects
/// or its agent list changes, once the machine's Mercury plugin gate is open (a Bot Chat made before the agent's instructions
/// are in place would keep the old text). An offline machine waits for its connection. Nothing runs in a self-check or headless
/// run, which connect to real machines.
/// </summary>
public sealed class BotChatDefaultsService : IDisposable
{
    private readonly GatewayPool _pool;
    private readonly MercuryPluginService _plugins;
    private readonly BotChatDefaults _defaults = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _lock = new();
    private bool _running, _again;

    /// <summary>Self-check and headless runs turn the whole service off: they reach the user's real machines.</summary>
    internal static bool Off { get; set; }

    /// <summary>How long one machine's pass may take before it is given up (the machine is tried again only after a restart).</summary>
    public static TimeSpan MachineDeadline { get; set; } = TimeSpan.FromSeconds(90);

    public BotChatDefaultsService(GatewayPool pool, MercuryPluginService plugins)
    {
        (_pool, _plugins) = (pool, plugins);
        if (Off) return;
        pool.Changed += Kick;
        plugins.Changed += Kick;
        // A remote's chat changes already reach pool.Changed; only this device's don't.
        foreach (var host in pool.Hosts)
        {
            if (host.IsLocal && host.Chats is { } chats) chats.Changed += Kick;
            if (host.IsLocal && host.Service is { } service) service.Changed += Kick;
        }
        Kick();
    }

    // One pass at a time; a change during a pass asks for one more, so a machine that connects meanwhile is not missed.
    private void Kick()
    {
        lock (_lock)
        {
            if (_stop.IsCancellationRequested) return;
            if (_running) { _again = true; return; }
            _running = true;
        }
        _ = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        while (true)
        {
            try
            {
                await Task.WhenAll(_pool.Hosts.Select(PassAsync)).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException || !_stop.IsCancellationRequested)
            {
                PeerLog.Write("bot-chat", $"pass failed: {e.GetType().Name}: {e.Message}");
            }
            lock (_lock)
            {
                if (!_again || _stop.IsCancellationRequested) { _running = false; return; }
                _again = false;
            }
        }
    }

    private async Task PassAsync(GatewayHost host)
    {
        if (host.Service?.State != GatewayState.Connected || host.Chats is not { BotChats: { } client, Catalog: { } catalog }) return;
        if (_plugins.Blocks(host.Id)) return;
        var roster = catalog.Profiles.Select(p => p.Profile).ToList();
        if (roster.Count == 0) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        deadline.CancelAfter(MachineDeadline);
        await _defaults.EnsureAsync(host.Id, host.Label, roster, client, deadline.Token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _pool.Changed -= Kick;
        _plugins.Changed -= Kick;
        foreach (var host in _pool.Hosts)
        {
            if (host.IsLocal && host.Chats is { } chats) chats.Changed -= Kick;
            if (host.IsLocal && host.Service is { } service) service.Changed -= Kick;
        }
        _stop.Cancel();
    }
}
