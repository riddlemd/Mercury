using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Mercury.Core.Groups.Board;

namespace Mercury.Core.Groups.Store;

/// <summary>
/// Where the Mercury plugin reads a member's rules on its own machine: <c>mercury/groups/&lt;id&gt;/members/&lt;profile&gt;.md</c>
/// (the rules exactly as pushed to a SOUL.md block, without the markers) and <c>&lt;profile&gt;.json</c> beside it (the group's name
/// and its board's address, project and env names; never a token). Layout: <c>docs/mercury-plugin.md</c>.
/// </summary>
public static partial class MemberRulesFiles
{
    public const string MembersFolder = "members";

    public static string Dir(string home, string id) => StorePaths.Join(home, "mercury", "groups", id, MembersFolder);

    public static string Rules(string home, string id, string profile) => StorePaths.Join(home, "mercury", "groups", id, MembersFolder, profile + ".md");

    public static string Meta(string home, string id, string profile) => StorePaths.Join(home, "mercury", "groups", id, MembersFolder, profile + ".json");

    /// <summary>A profile name that is safe as a file name (Hermes's own profile shape), so a member can't name a path.</summary>
    public static bool ValidProfile(string? profile) => profile is not null && ProfileShape().IsMatch(profile);

    /// <summary>The member's details file: the group, its id, the profile, the board (null without one) and the member's board
    /// username when the group names it.</summary>
    public static string MetaJson(string groupName, string groupId, string profile, BoardConfig board, string? user, string? soulMarker = null, string? agentId = null)
    {
        var meta = new JsonObject
        {
            ["version"] = 1,
            ["group"] = groupName,
            ["group_id"] = groupId,
            ["profile"] = profile,
            ["board"] = board.IsSet
                ? new JsonObject
                {
                    ["kind"] = BoardConfig.KindKey(board.Kind),
                    ["url"] = BoardConfig.CleanUrl(board.Url),
                    ["project"] = board.Project,
                    ["token_env"] = BoardNames.TokenEnv(groupId),
                    ["url_env"] = BoardNames.UrlEnv(groupId),
                    ["user_env"] = BoardNames.UserEnv(groupId),
                }
                : null,
        };
        if (user is { Length: > 0 }) meta["user"] = user;
        // The plugin skips this group while the profile's SOUL.md still holds this marker (a block not moved yet).
        if (soulMarker is { Length: > 0 }) meta["soul_marker"] = soulMarker;
        // The member's permanent id: a renamed profile's plugin finds this file by it until Mercury rewrites it under the new name.
        if (agentId is { Length: > 0 }) meta["agent_id"] = agentId;
        return meta.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$")]
    private static partial Regex ProfileShape();
}

/// <summary>One member's rules as the plugin would serve them: on which machine, for which profile, the text and the details file.</summary>
public sealed record MemberRulesItem(string MachineId, string Profile, string Rules, string Meta, bool Ready = true);

public enum RulesFileOutcome { Written, Unchanged, Offline, Removed, Failed }

public sealed record RulesFileResult(string MachineId, string Profile, RulesFileOutcome Outcome, string? Note = null);

/// <summary>
/// Keeps the plugin's rules files in step with the group: every member on a reachable machine gets its file written when it is
/// missing or the rendered text changed (a SOUL.md block not moved yet is covered by the plugin's marker guard, so rules are never
/// served twice); files of profiles no longer in the group are removed from the machines named for pruning.
/// </summary>
public static class MemberRulesSync
{
    public static async Task<IReadOnlyList<RulesFileResult>> RefreshAsync(string groupId, IReadOnlyList<MemberRulesItem> items, IReadOnlyList<StoreMachine> machines,
        IEnumerable<string> prune, CancellationToken ct, IReadOnlyList<MemberRulesItem>? keepItems = null)
    {
        keepItems ??= items;
        var results = new List<RulesFileResult>();
        foreach (var item in items)
        {
            var m = machines.FirstOrDefault(x => x.Id == item.MachineId);
            if (m is null || !m.Online) { results.Add(new(item.MachineId, item.Profile, RulesFileOutcome.Offline)); continue; }
            if (!MemberRulesFiles.ValidProfile(item.Profile)) { results.Add(new(item.MachineId, item.Profile, RulesFileOutcome.Failed, "not a profile name")); continue; }
            try
            {
                var home = await m.Files.HomeAsync(ct).ConfigureAwait(false);
                var had = await m.Files.ReadTextAsync(MemberRulesFiles.Rules(home, groupId, item.Profile), ct).ConfigureAwait(false);
                var meta = had is null ? null : await m.Files.ReadTextAsync(MemberRulesFiles.Meta(home, groupId, item.Profile), ct).ConfigureAwait(false);
                if (had == item.Rules && meta == item.Meta) { results.Add(new(item.MachineId, item.Profile, RulesFileOutcome.Unchanged)); continue; }
                await WriteAsync(m.Files, groupId, item, ct).ConfigureAwait(false);
                results.Add(new(item.MachineId, item.Profile, RulesFileOutcome.Written));
            }
            catch (MachineFilesException e)
            {
                results.Add(new(item.MachineId, item.Profile, RulesFileOutcome.Failed, e.Message));
            }
        }
        foreach (var machineId in prune.Distinct())
        {
            if (machines.FirstOrDefault(x => x.Id == machineId) is not { Online: true } m) continue;
            var keep = keepItems.Where(i => i.MachineId == machineId).Select(i => i.Profile).ToHashSet(StringComparer.OrdinalIgnoreCase);
            try
            {
                var home = await m.Files.HomeAsync(ct).ConfigureAwait(false);
                foreach (var entry in await m.Files.ListAsync(MemberRulesFiles.Dir(home, groupId), ct).ConfigureAwait(false) ?? [])
                {
                    // Only the plugin's own two file kinds are Mercury's to remove; anything else in the folder is left alone.
                    if (entry.IsDirectory || Path.GetExtension(entry.Name) is not (".md" or ".json")) continue;
                    var profile = Path.GetFileNameWithoutExtension(entry.Name);
                    if (keep.Contains(profile) || !MemberRulesFiles.ValidProfile(profile)) continue;
                    await m.Files.DeleteAsync(entry.Path, false, ct).ConfigureAwait(false);
                    if (entry.Name.EndsWith(".md", StringComparison.Ordinal)) results.Add(new(machineId, profile, RulesFileOutcome.Removed));
                }
            }
            catch (MachineFilesException e)
            {
                results.Add(new(machineId, "", RulesFileOutcome.Failed, e.Message));
            }
        }
        return results;
    }

    /// <summary>Writes one member's rules file and details file, making the folder first.</summary>
    public static async Task WriteAsync(IMachineFiles files, string groupId, MemberRulesItem item, CancellationToken ct)
    {
        if (!MemberRulesFiles.ValidProfile(item.Profile)) throw new MachineFilesException($"“{item.Profile}” isn't a profile name");
        var home = await files.HomeAsync(ct).ConfigureAwait(false);
        await files.MkdirAsync(MemberRulesFiles.Dir(home, groupId), ct).ConfigureAwait(false);
        // The details first: the plugin treats a rules file without them as rules only, never the other way round.
        await files.WriteTextAsync(MemberRulesFiles.Meta(home, groupId, item.Profile), item.Meta, ct).ConfigureAwait(false);
        await files.WriteTextAsync(MemberRulesFiles.Rules(home, groupId, item.Profile), item.Rules, ct).ConfigureAwait(false);
    }

    public static async Task<string?> ReadAsync(IMachineFiles files, string groupId, string profile, CancellationToken ct)
    {
        if (!MemberRulesFiles.ValidProfile(profile)) return null;
        var home = await files.HomeAsync(ct).ConfigureAwait(false);
        return await files.ReadTextAsync(MemberRulesFiles.Rules(home, groupId, profile), ct).ConfigureAwait(false);
    }

    /// <summary>Removes one member's rules file and details file (a missing one is fine).</summary>
    public static async Task DeleteAsync(IMachineFiles files, string groupId, string profile, CancellationToken ct)
    {
        if (!MemberRulesFiles.ValidProfile(profile)) return;
        var home = await files.HomeAsync(ct).ConfigureAwait(false);
        foreach (var path in new[] { MemberRulesFiles.Rules(home, groupId, profile), MemberRulesFiles.Meta(home, groupId, profile) })
            if (await files.StatAsync(path, ct).ConfigureAwait(false) is not null) await files.DeleteAsync(path, false, ct).ConfigureAwait(false);
    }
}
