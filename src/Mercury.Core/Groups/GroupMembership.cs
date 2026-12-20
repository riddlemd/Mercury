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

    private static string Open(string groupKey) => OpenMarker(groupKey);

    private static string Close(string groupKey) => CloseMarker(groupKey);

    public static string Block(string groupKey, string rules) => $"{Open(groupKey)}\n{rules}\n{Close(groupKey)}";

    /// <summary>A new member's instructions: the identity line, then the group's block.</summary>
    public static string Soul(string groupName, string groupKey, string machine, string rules, string? identityTemplate = null) =>
        $"{FillIdentity(identityTemplate, groupName, machine)}\n\n{Block(groupKey, rules)}\n";

    public static bool HasBlock(string soul, string groupKey) => soul.Contains(Open(groupKey), StringComparison.Ordinal);

    /// <summary>The instructions with the group's block added at the end, or null when they already carry it.</summary>
    public static string? AppendBlock(string soul, string groupKey, string rules)
    {
        if (HasBlock(soul, groupKey)) return null;
        var kept = soul.TrimEnd();
        return kept.Length == 0 ? Block(groupKey, rules) + "\n" : $"{kept}\n\n{Block(groupKey, rules)}\n";
    }

    /// <summary>Typed platforms (<c>macOS, linux (Docker, arm64)</c>) as a list: split at commas outside parentheses, blanks dropped.</summary>
    public static IReadOnlyList<string> ParsePlatforms(string text)
    {
        var items = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i < text.Length)
            {
                if (text[i] is '(' or '[') depth++;
                else if (text[i] is ')' or ']') depth = Math.Max(0, depth - 1);
                if (!(text[i] == ',' && depth == 0)) continue;
            }
            if (text[start..i].Trim() is { Length: > 0 } item) items.Add(item);
            start = i + 1;
        }
        return items;
    }

    /// <summary>The <c>message_agent</c> target the other members use: the machine's name in lower case, a slash, the profile.</summary>
    public static string Reach(string machine, string profile) => $"{machine.Trim().ToLowerInvariant()}/{profile}";
}

/// <summary>One member to add: where (group file, machine), who (profile, name, platforms) and how (a new agent or an existing one).</summary>
/// <param name="FileMachine">The machine as the group file writes it (the machine's label; this Mac's short host name).</param>
/// <param name="RulesToAdd">An existing agent: the rules to append to its instructions as the group's block; null leaves them alone.</param>
public sealed record AddMemberRequest(
    string GroupKey, string GroupPath, string GroupName, string HostId, string HostLabel, string FileMachine,
    string Profile, string DisplayName, IReadOnlyList<string> Platforms,
    bool CreateNew, string? CloneFrom, string? CloneLabel, string? Soul, string? RulesToAdd, bool LeaderIfFirst = false)
{
    /// <summary>The entry the group file gets.</summary>
    public GroupMember Member => new(DisplayName, Profile, FileMachine, Platforms, GroupMembership.Reach(FileMachine, Profile));

    /// <summary>What running this would send and write, without sending or writing anything.</summary>
    public JsonObject Preview() => new()
    {
        ["machine"] = HostLabel,
        ["create"] = CreateNew ? AgentsClient.CreateBody(Profile, string.IsNullOrEmpty(CloneFrom) ? null : CloneFrom, Soul) : null,
        ["addRulesToInstructions"] = !CreateNew && !string.IsNullOrWhiteSpace(RulesToAdd),
        ["member"] = new JsonObject
        {
            ["name"] = Member.Name, ["profile"] = Member.Profile, ["machine"] = Member.Machine,
            ["platforms"] = new JsonArray([.. Member.Platforms.Select(p => (JsonNode?)JsonValue.Create(p))]), ["reach"] = Member.Reach,
        },
    };
}

/// <summary>
/// One member being added: create the agent on its machine (or add the group's rules to an existing agent's instructions),
/// then write the member into the group file. The file is checked first so nothing is created for a member the file
/// would refuse, and written last so a failed create leaves it alone. Runs on without any dialog; the person may stop waiting.
/// </summary>
public sealed class MemberAddition(AddMemberRequest request, AgentsClient agents, Func<Task> refresh)
{
    private readonly CancellationTokenSource _stop = new();
    private AgentCreation? _creation;

    public AddMemberRequest Request { get; } = request;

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
        catch (Exception e) when (State == CreationState.Running && e is not OperationCanceledException)
        {
            // Never leave the person watching a spinner that will not end.
            Finish(CreationState.Failed, $"Couldn't add {Request.DisplayName}: {e.Message}");
        }
    }

    private async Task RunCoreAsync()
    {
        var member = Request.Member;
        try
        {
            // Would the file take this member? Nothing is created or saved for one it refuses.
            GroupFileEditor.AddMember(File.ReadAllText(Request.GroupPath), member);
        }
        catch (Exception e) when (e is GroupEditException or IOException or UnauthorizedAccessException)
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
        else if (!string.IsNullOrWhiteSpace(Request.RulesToAdd))
        {
            Set("Saving instructions…", $"Adding the group's rules to {Request.DisplayName}'s instructions.");
            try
            {
                var (soul, _) = await agents.GetSoulAsync(Request.Profile, _stop.Token).ConfigureAwait(false);
                if (GroupMembership.AppendBlock(soul, Request.GroupKey, Request.RulesToAdd) is { } next)
                    await agents.SaveSoulAsync(Request.Profile, next, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                Finish(CreationState.Stopped, $"Stopped waiting. {Request.DisplayName}'s instructions may or may not have been saved; it isn't in the group yet.");
                return;
            }
            catch (Exception e) when (Settings.SettingsPageState.IsRefusal(e))
            {
                Finish(CreationState.Failed, e is Gateway.GatewayRpcException rpc ? rpc.Reason : $"Couldn't save {Request.DisplayName}'s instructions on {Request.HostLabel}.");
                return;
            }
        }

        Set("Adding to the group file…", $"Writing {member.Name} into {Request.GroupName}.");
        try
        {
            GroupFileWriter.Edit(Request.GroupPath, text => GroupFileEditor.AddMember(text, member, leaderIfFirst: Request.LeaderIfFirst));
        }
        catch (GroupEditException e)
        {
            Finish(CreationState.Failed, created
                ? $"“{Request.Profile}” was created on {Request.HostLabel}, but the group file wasn't changed: {e.Message} Add it again with “Existing agent”."
                : e.Message);
            return;
        }
        Finish(CreationState.Done, null);
    }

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
