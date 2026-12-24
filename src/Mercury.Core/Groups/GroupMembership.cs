using System.Text.Json.Nodes;
using Mercury.Core.Agents;

namespace Mercury.Core.Groups;

/// <summary>
/// The rules for adding a bot to a collaboration group: the name a new agent gets, which agent it copies, the
/// instructions it starts with (an identity line and the group's rules between markers) and how a member is written
/// into the group file. Rules: <c>docs/collab-groups.md</c>.
/// </summary>
public static class GroupMembership
{
    private const int MaxName = 64;

    /// <summary>Typed text as a profile-name piece: lower case, other characters dashes, no dangling dashes.</summary>
    public static string Slug(string text) => AgentNames.Slug(text).Trim('-', '_');

    /// <summary>A machine's name without its domain (<c>Laptop.local</c> is <c>Laptop</c>).</summary>
    public static string ShortHost(string name)
    {
        var t = name.Trim();
        var dot = t.IndexOf('.');
        return dot > 0 ? t[..dot] : t;
    }

    /// <summary>The new agent's suggested name: the group's slug, a dash, the machine's slug, cut to a profile name's length.</summary>
    public static string DefaultName(string groupKey, string machine, string? pattern = null)
    {
        var shape = string.IsNullOrWhiteSpace(pattern) ? CollabDefaults.DefaultNamePattern : pattern;
        var joined = System.Text.RegularExpressions.Regex.Replace(Slug(shape.Replace("{group}", Slug(groupKey), StringComparison.Ordinal).Replace("{machine}", Slug(machine), StringComparison.Ordinal)), "-{2,}", "-");
        return (joined.Length > MaxName ? joined[..MaxName] : joined).Trim('-', '_');
    }

    /// <summary>Null when <paramref name="name"/> may be created on <paramref name="machine"/>, else why not.</summary>
    public static string? NameProblem(string name, IEnumerable<string> existingAgents, string machine) =>
        AgentNames.Problem(name)
        ?? (existingAgents.Any(a => a.Equals(name, StringComparison.OrdinalIgnoreCase)) ? $"An agent named “{name}” already exists on {machine}." : null);

    /// <summary>The agent a new member copies: a member's agent already on that machine, else <c>default</c>, else none (blank).</summary>
    public static string CloneSource(IEnumerable<(string? HostId, string? Profile)> members, string hostId, IEnumerable<string> agents, CloneDefault policy = CloneDefault.SameMachineMember)
    {
        var have = agents.ToList();
        if (policy == CloneDefault.Blank) return "";
        if (policy == CloneDefault.DefaultAgent) return have.Contains("default") ? "default" : "";
        var own = members.Where(m => m.HostId == hostId && m.Profile is not null)
            .Select(m => have.FirstOrDefault(a => a.Equals(m.Profile, StringComparison.OrdinalIgnoreCase))).FirstOrDefault(a => a is not null);
        return own ?? (have.Contains("default") ? "default" : "");
    }

    /// <summary>The group's rules: the file's body before its <c>## Board</c> (the board is the members' own notes and goes stale in an agent's instructions).</summary>
    public static string Rules(string body) => GroupFileEditor.BeforeBoard(body);

    public static string Identity(string groupName, string machine) => FillIdentity(CollabDefaults.DefaultIdentity, groupName, machine);

    /// <summary>The identity line from a template with <c>{group}</c> and <c>{machine}</c>; blank uses the default.</summary>
    public static string FillIdentity(string? template, string groupName, string machine) =>
        (string.IsNullOrWhiteSpace(template) ? CollabDefaults.DefaultIdentity : template).Replace("{group}", groupName, StringComparison.Ordinal).Replace("{machine}", machine, StringComparison.Ordinal);

    public static string OpenMarker(string groupKey) => $"<!-- collab-group:{Slug(groupKey)} -->";

    public static string CloseMarker(string groupKey) => $"<!-- /collab-group:{Slug(groupKey)} -->";

    /// <summary>A new member's instructions: the identity line only. The group's rules reach it through the Mercury plugin's rules file.</summary>
    public static string Soul(string groupName, string machine, string? identityTemplate = null) =>
        $"{FillIdentity(identityTemplate, groupName, machine)}\n";

    /// <summary>Whether the instructions still carry the group's block from before the plugin (read for the move to rules files).</summary>
    public static bool HasBlock(string soul, string groupKey) => soul.Contains(OpenMarker(groupKey), StringComparison.Ordinal);

    /// <summary>The <c>message_agent</c> target the other members use: the machine's name in lower case, a slash, the profile.</summary>
    public static string Reach(string machine, string profile) => $"{machine.Trim().ToLowerInvariant()}/{profile}";
}

/// <summary>One member to add: where (group file, machine), who (profile, tags) and how (a new agent or an existing one). A member
/// has no display name: it is shown by its reach. The group's rules reach it through its rules file for the Mercury plugin, never
/// its instructions.</summary>
/// <param name="FileMachine">The machine as the group file writes it (the machine's label; this Mac's short host name).</param>
public sealed record AddMemberRequest(
    string GroupKey, string GroupName, string HostId, string HostLabel, string FileMachine,
    string Profile, IReadOnlyList<string> Tags,
    bool CreateNew, string? CloneFrom, string? CloneLabel, string? Soul, bool LeaderIfFirst = false)
{
    /// <summary>The entry the group file gets.</summary>
    public GroupMember Member => new(Profile, FileMachine, MemberTags.NormalizeAll(Tags), GroupMembership.Reach(FileMachine, Profile));

    /// <summary>How the member is shown while it is added: its reach.</summary>
    public string Label => Member.Label;

    /// <summary>What running this would send and write, without sending or writing anything.</summary>
    public JsonObject Preview() => new()
    {
        ["machine"] = HostLabel,
        ["create"] = CreateNew ? AgentsClient.CreateBody(Profile, string.IsNullOrEmpty(CloneFrom) ? null : CloneFrom, Soul) : null,
        ["rulesFile"] = true,
        ["member"] = new JsonObject
        {
            ["profile"] = Member.Profile, ["machine"] = Member.Machine,
            ["tags"] = new JsonArray([.. Member.Tags.Select(p => (JsonNode?)JsonValue.Create(p))]), ["reach"] = Member.Reach,
        },
    };
}

/// <summary>
/// One member being added: create the agent on its machine when it is new, write the member into the group file, then write its
/// rules file. The file is checked first so nothing is created for a member the file would refuse, and written before the rules
/// file so the rules are rendered from the group that has it. Runs on without any dialog; the person may stop waiting.
/// </summary>
/// <param name="agentId">The new member's permanent agent id, read from or made in its agent's home. When it gives none (or throws) the
/// member is not added: a member is never written without its id.</param>
public sealed class MemberAddition(AddMemberRequest request, AgentsClient agents, Func<Task> refresh, IGroupText text, Func<CancellationToken, Task>? writeRules = null,
    Func<CancellationToken, Task<string?>>? agentId = null)
{
    private readonly CancellationTokenSource _stop = new();
    private AgentCreation? _creation;
    private bool _added;

    public AddMemberRequest Request { get; } = request;

    /// <summary>The group's text in the group store.</summary>
    public IGroupText Text { get; } = text;

    public CreationState State { get; private set; }

    public string Step { get; private set; } = "Checking the group file…";

    public string Detail { get; private set; } = "";

    /// <summary>Why it failed, or what a stopped wait leaves open.</summary>
    public string? Error { get; private set; }

    public DateTimeOffset Started { get; } = DateTimeOffset.Now;

    public event Action? Changed;

    public void Stop()
    {
        if (State != CreationState.Running) return;
        _stop.Cancel();
        _creation?.Stop();
    }

    public async Task RunAsync()
    {
        try { await RunCoreAsync().ConfigureAwait(false); }
        // An HTTP timeout is also an OperationCanceledException: only our own stop ends Stopped, a timeout is a failure.
        catch (OperationCanceledException) when (State == CreationState.Running && _stop.IsCancellationRequested)
        {
            Finish(CreationState.Stopped, _added
                ? $"Stopped waiting. {Request.Label} is already in the group; Mercury writes its rules file on the next save or sync."
                : "Stopped waiting. The group file was not changed.");
        }
        catch (Exception e) when (State == CreationState.Running)
        {
            // Never leave the person watching a spinner that will not end.
            Finish(CreationState.Failed, $"Couldn't add {Request.Label}: {Why(e)}");
        }
    }

    private async Task RunCoreAsync()
    {
        var member = Request.Member;
        try
        {
            // Would the file take this member? Nothing is created or saved for one it refuses.
            GroupFileEditor.AddMember(await Text.ReadAsync(_stop.Token).ConfigureAwait(false), member);
        }
        catch (Exception e) when (e is GroupEditException or Store.MachineFilesException)
        {
            Finish(CreationState.Failed, e is GroupEditException ? e.Message : $"Couldn't read the group file: {e.Message}");
            return;
        }

        var created = false;
        if (Request.CreateNew)
        {
            var creation = _creation = new AgentCreation(Request.HostId, Request.HostLabel, Request.Profile,
                string.IsNullOrEmpty(Request.CloneFrom) ? null : Request.CloneFrom, Request.CloneLabel, Request.Soul);
            creation.Changed += () => Set(creation.Step, creation.Detail);
            Set(creation.Step, creation.Detail);
            if (_stop.IsCancellationRequested) creation.Stop();
            await creation.RunAsync(agents, refresh).ConfigureAwait(false);
            if (creation.State != CreationState.Done)
            {
                Finish(creation.State, creation.Error);
                return;
            }
            created = true;
        }

        if (agentId is not null)
        {
            // The id travels with the agent (a profile rename moves its home), so a member the id can't be had for is not written.
            string? id;
            try { id = await agentId(_stop.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is Store.MachineFilesException or GroupEditException)
            {
                Finish(CreationState.Failed, NoId(created, e.Message));
                return;
            }
            if (id is null)
            {
                Finish(CreationState.Failed, NoId(created, "its machine didn't say where the agent lives, or its id file isn't one Mercury can read"));
                return;
            }
            member = member with { AgentId = id };
        }
        Set("Adding to the group file…", $"Writing {member.Label} into {Request.GroupName}.");
        try
        {
            if (await Text.EditAsync(text => GroupFileEditor.AddMember(text, member, leaderIfFirst: Request.LeaderIfFirst), "add-member", $"Added {member.Label}").ConfigureAwait(false) is { } refused)
                throw new GroupEditException(refused);
        }
        catch (GroupEditException e)
        {
            Finish(CreationState.Failed, created
                ? $"“{Request.Profile}” was created on {Request.HostLabel}, but the group file wasn't changed: {e.Message} Add it again with “Existing agent”."
                : e.Message);
            return;
        }
        _added = true;
        if (writeRules is not null)
        {
            Set("Writing its rules file…", $"Writing {member.Label}'s rules for the Mercury plugin on {Request.HostLabel}.");
            try { await writeRules(_stop.Token).ConfigureAwait(false); }
            catch (Exception e) when (!_stop.IsCancellationRequested)
            {
                // The member is in the group; its rules file follows on the next save or sync.
                Set("Added", $"Its rules file wasn't written yet ({Why(e)}); Mercury writes it on the next save or sync.");
            }
        }
        Finish(CreationState.Done, null);
    }

    private string NoId(bool created, string why) => created
        ? $"“{Request.Profile}” was created on {Request.HostLabel}, but it wasn't added to the group: it has no agent id ({why}). Add it again with “Existing agent”."
        : $"Couldn't add {Request.Label}: it has no agent id ({why}).";

    private static string Why(Exception e) => e is OperationCanceledException ? "the machine didn't answer in time" : e.Message;

    private void Set(string step, string detail)
    {
        (Step, Detail) = (step, detail);
        Changed?.Invoke();
    }

    private void Finish(CreationState state, string? error)
    {
        (State, Error) = (state, error);
        Changed?.Invoke();
    }
}
