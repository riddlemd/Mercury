using Mercury.Core.Chat;
using Mercury.Core.Sessions;
using Mercury.Core.Tabs;

namespace Mercury.Core.Gateway;

/// <summary>One machine in the chats panel: this device or a remote, its connection and its chat list.</summary>
public sealed record GatewayHost(string Id, string Label, GatewayService? Service, ChatsService? Chats, string? Problem)
{
    public bool IsLocal => Id == GatewayPool.LocalId;
}

/// <summary>
/// This device's gateway plus every remote in the Hermes home's shared registry, each with its own connection and
/// chat list, in the registry's order. Remotes connect alongside this device; one that doesn't answer (asleep,
/// offline, dropped) is retried with a growing pause, one that refuses its token every 2 minutes.
/// </summary>
public sealed class GatewayPool : IAsyncDisposable
{
    /// <summary>The id the panel and tabs use for this device's own gateway; no remote may take it.</summary>
    public const string LocalId = "local";

    private readonly List<GatewayHost> _hosts;

    public GatewayPool(GatewayService local, ChatsService localChats, ChatHub hub, TabStore tabs, IEnumerable<RemoteEndpoint> remotes)
    {
        _hosts = [new GatewayHost(GatewayPool.LocalId, "This device", local, localChats, null)];
        // Connection log lines name the machine as the panel does.
        local.LogLabel ??= "This device";
        // Open chats learn their row (source, origin, last model) from their own machine's listing.
        hub.MachineLabel = id => Find(id)?.Label;
        hub.Listing = session => ChatsFor(session.Gateway)?.Catalog?.FindRow(session.Profile, session.SessionId);
        localChats.Changed += () => hub.ListingChanged(GatewayPool.LocalId);
        foreach (var remote in remotes)
        {
            if (_hosts.Any(h => h.Id == remote.Id)) continue;
            if (remote.Target is not { } target)
            {
                _hosts.Add(new GatewayHost(remote.Id, remote.Label, null, null, remote.Problem));
                continue;
            }
            var service = new GatewayService(target) { LogLabel = remote.Label };
            var chats = new ChatsService(service, tabs, gatewayId: remote.Id);
            hub.AddGateway(remote.Id, service);
            service.Changed += () => Changed?.Invoke();
            chats.Changed += () => Changed?.Invoke();
            var id = remote.Id;
            chats.Changed += () => hub.ListingChanged(id);
            _hosts.Add(new GatewayHost(remote.Id, remote.Label, service, chats, null));
        }
        foreach (var host in _hosts)
        {
            var update = Updates.Add(new Mercury.Core.Updates.MachineUpdate(host.Id, host.Label, () => host.Chats?.Updates));
            if (host.Chats is { } hostChats) hostChats.Changed += update.Observe;
            update.Observe();
        }
    }

    /// <summary>Each machine's Hermes version and update: checked when the machine connects (and reconnects), never on a timer.</summary>
    public Mercury.Core.Updates.MachineUpdates Updates { get; } = new();

    public IReadOnlyList<GatewayHost> Hosts => _hosts;

    public GatewayHost? Find(string id) => _hosts.Find(h => h.Id == id);

    /// <summary>The chat list of <paramref name="gateway"/>'s machine; null for an unknown or unusable one.</summary>
    public ChatsService? ChatsFor(string gateway) => Find(gateway)?.Chats;

    /// <summary>The display name of the chat's agent (its card label), else the profile name before the agent list loads.</summary>
    public string AgentLabel(Tabs.SessionRef chat) => ChatsFor(chat.Gateway)?.Catalog?.Find(chat.Profile)?.Profile?.Label ?? chat.Profile;

    /// <summary>This device's own name (its host name, e.g. "Tower"): what other places call this machine where "This device"
    /// would be ambiguous. Null keeps the host's label.</summary>
    public string? LocalMachineName { get; set; }

    /// <summary>The machine's own name: This device's host name, a remote's label.</summary>
    public string MachineName(GatewayHost host) => host.IsLocal && LocalMachineName is { Length: > 0 } name ? name : host.Label;

    /// <summary>Every agent each machine last listed, with its machine's own name.</summary>
    public IReadOnlyList<AgentPlace> AgentPlaces() =>
        [.. _hosts.SelectMany(h => (h.Chats?.Catalog?.Profiles ?? []).Select(p => new AgentPlace(h.Id, MachineName(h), p.Profile.Name, p.Profile.Label)))];

    /// <summary>The chat's agent as shown outside its machine's section: its name, plus its machine when another machine has an
    /// agent of the same name (<see cref="AgentLabels"/>).</summary>
    public string DistinctAgentLabel(Tabs.SessionRef chat) => AgentLabels.Distinct(chat.Gateway, chat.Profile, AgentPlaces());

    /// <summary>The machine to add after anything of the chat's (a tab's title): its own name when its agent's name is shared
    /// with an agent on another machine, else null.</summary>
    public string? SharedNameMachine(Tabs.SessionRef? chat)
    {
        if (chat is null || Find(chat.Gateway) is not { } host) return null;
        return AgentLabels.Shares(chat.Gateway, chat.Profile, AgentPlaces()) ? MachineName(host) : null;
    }

    /// <summary>The agent a message's sender is, searched on every machine; null when none lists it.</summary>
    public Chat.KnownAgent? FindAgent(string? handle, string? name) =>
        Chat.AgentCard.Resolve(handle, name, _hosts.SelectMany(h => (h.Chats?.Catalog?.Profiles ?? []).Select(p => (h.Id, p.Profile))));

    /// <summary>Other names a machine answers to in a sender's reach (the peer names its group members' reach uses), by machine
    /// id; set by the app from the group store.</summary>
    public Func<IEnumerable<(string HostId, string Name)>>? MachineAliases { get; set; }

    /// <summary>An incoming agent message's sender, placed by the machine its stamp or <c>Reply to:</c> line names
    /// (<see cref="Chat.AgentCard.ResolveSender"/>). <paramref name="sameMachineGateway"/> is the chat's own machine, used when the
    /// message says its sender is on the same machine.</summary>
    public Chat.SenderView FindSender(string? handle, string? name, string? machine, string? sameMachineGateway = null)
    {
        if (SenderPlaces?.Invoke() is { } fake) return Chat.AgentCard.ResolveSender(handle, name, machine, fake.Agents, fake.Machines, sameMachineGateway);
        var aliases = (MachineAliases?.Invoke() ?? []).ToList();
        var machines = _hosts.Select(h => new Chat.SenderMachine(h.Id, MachineName(h),
            [MachineName(h), h.Label, .. aliases.Where(a => a.HostId == h.Id).Select(a => a.Name)]));
        return Chat.AgentCard.ResolveSender(handle, name, machine, _hosts.SelectMany(h => (h.Chats?.Catalog?.Profiles ?? []).Select(p => (h.Id, p.Profile))), machines, sameMachineGateway);
    }

    /// <summary>Replaces the machines and agents a sender is placed among; the self-check sets fake ones so its cards don't depend
    /// on the person's real rosters (a handle on two machines needs two machines). Null uses the connected machines.</summary>
    public Func<(IReadOnlyList<(string Gateway, ProfileInfo Profile)> Agents, IReadOnlyList<Chat.SenderMachine> Machines)>? SenderPlaces { get; set; }

    /// <summary>The agent <paramref name="chat"/> belongs to, from its machine's last roster (kept while the machine is offline).</summary>
    public Sessions.ChatOwner? OwnerOf(Tabs.SessionRef? chat) =>
        chat is null || Find(chat.Gateway) is not { } host ? null
            : Sessions.ChatOwner.Resolve(chat, host.Chats?.Catalog?.Profiles.Select(p => p.Profile).ToList(), host.Label, !host.IsLocal);

    /// <summary>Raised on any thread when a remote's connection or chat list changes.</summary>
    public event Action? Changed;

    /// <summary>Connects every remote (this device connects on its own) and keeps each connected: a remote that doesn't
    /// answer, or drops (sleep, network), is retried by its service, a refused token every 2 minutes.</summary>
    public void Start()
    {
        foreach (var host in _hosts)
            if (!host.IsLocal) host.Service?.KeepConnected();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts.Where(h => !h.IsLocal))
        {
            if (host.Chats is not null) await host.Chats.DisposeAsync().ConfigureAwait(false);
            if (host.Service is not null) await host.Service.DisposeAsync().ConfigureAwait(false);
        }
    }
}
