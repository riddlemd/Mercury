using Mercury.Core.Groups;
using Mercury.Core.Groups.Store;

namespace Mercury.Tests;

/// <summary>Three fake Hermes machines (a Mac home, a Windows home, a Linux home) in memory, and Mercury instances over them.</summary>
internal sealed class StoreWorld
{
    public DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    public readonly MemoryMachineFiles Mac;
    public readonly MemoryMachineFiles Win;
    public readonly MemoryMachineFiles Lin;
    public readonly Dictionary<string, bool> Online = new() { ["local"] = true, ["win"] = true, ["lin"] = true };

    public StoreWorld()
    {
        Mac = new MemoryMachineFiles("/Users/person/.hermes", () => Now);
        Win = new MemoryMachineFiles(@"C:\Users\person\AppData\Local\hermes", () => Now);
        Lin = new MemoryMachineFiles("/home/person/.hermes", () => Now);
    }

    public IReadOnlyList<StoreMachine> Machines =>
    [
        new("local", "This device", "mac", true, Online["local"], Mac, ["mac.local"]),
        new("win", "win", "win", false, Online["win"], Win),
        new("lin", "lin", "lin", false, Online["lin"], Lin),
    ];

    public HermesGroupStore Store(string instance = "i-a", string name = "Mercury on mac") => new(() => Machines, () => new InstanceIdentity(instance, name), () => Now);

    public MemoryMachineFiles Files(string id) => id switch { "local" => Mac, "win" => Win, _ => Lin };

    public const string Id = "studio-abc123";

    public const string Text = "---\ngroup: Studio\ngoal: Ship it.\nleader: Ann\nmembers:\n  - name: Ann\n    profile: ann\n    machine: mac\n  - name: Bo\n    profile: bo\n    machine: win\n  - name: Cy\n    profile: cy\n    machine: lin\n---\n# Rules\n\nBe brief.\n\n## Board\n### Ann\n- Now: a\n\n### Bo\n- Now: b\n\n### Cy\n- Now: c\n";

    public string GroupPath(MemoryMachineFiles m) => StorePaths.GroupFile(m.Home, Id);

    public string MetaPath(MemoryMachineFiles m) => StorePaths.Meta(m.Home, Id);

    public GroupMeta Meta(MemoryMachineFiles m) => GroupMeta.Parse(m.Read(MetaPath(m)))!;

    /// <summary>A store with Studio created on the Mac (its home), mirrored to both others, and read.</summary>
    public async Task<HermesGroupStore> SeededAsync(string instance = "i-a", string name = "Mercury on mac")
    {
        var store = Store(instance, name);
        Assert.Null(await store.CreateAsync(Text, "local", () => "abc123"));
        await store.RefreshAsync();
        return store;
    }
}

public class HermesGroupStoreTests
{
    [Theory]
    [InlineData("leader: Bo\n", "win")]
    [InlineData("leader: Nobody\n", "local")]
    [InlineData("", "local")]
    public void Given_a_group_When_its_default_home_is_picked_Then_it_is_the_leaders_machine_else_the_first_members(string leader, string home)
    {
        var w = new StoreWorld();
        var text = StoreWorld.Text.Replace("leader: Ann\n", leader, StringComparison.Ordinal);
        Assert.Equal(home, w.Store().DefaultHome(GroupFileParser.Parse(text, "g.md").Group!)?.Id);
    }

    [Fact]
    public async Task Given_the_home_meta_moved_to_a_newer_rev_alone_When_writing_Then_the_moved_rev_refuses_it()
    {
        // Given: another Mercury's meta at rev 2 with the group file untouched
        var w = new StoreWorld();
        var store = await w.SeededAsync();
        w.Mac.Put(w.MetaPath(w.Mac), (w.Meta(w.Mac) with { Rev = 2, InstanceName = "Mercury on desk", UpdatedAt = w.Now }).ToText());

        // When
        var result = await store.EditAsync(StoreWorld.Id, t => GroupFileEditor.SetHeader(t, "Studio", "Mine.", null), "settings");

        // Then
        Assert.False(result.Ok);
        Assert.Equal("Mercury on desk", result.Conflict!.By);
        Assert.DoesNotContain("Mine.", w.Mac.Read(w.GroupPath(w.Mac)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Given_the_home_moved_while_the_old_home_was_away_and_the_new_home_is_offline_When_read_Then_the_old_homes_stale_copy_does_not_take_over()
    {
        // Given
        var w = new StoreWorld();
        var store = await w.SeededAsync();
        w.Online["local"] = false;
        await store.RefreshAsync();
        await store.MakeHomeAsync(StoreWorld.Id, "win");

        // When: the old home is back while the new one is away
        w.Online["win"] = false;
        w.Online["local"] = true;
        await store.RefreshAsync();

        // Then
        var g = store.Find(StoreWorld.Id)!;
        Assert.Equal("win", g.Home);
        Assert.False(g.Editable);
        Assert.Equal(("lin", 2), (g.SourceMachineId, g.Rev));
        Assert.Contains("home: mac\n", w.Mac.Read(w.GroupPath(w.Mac)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Given_the_home_changed_a_members_section_while_that_machine_was_away_When_it_returns_Then_its_stale_copy_never_reverts_the_home()
    {
        // Given: Cy's section changed on the home (by hand) while the Linux machine was offline
        var w = new StoreWorld();
        var store = await w.SeededAsync();
        w.Online["lin"] = false;
        await store.RefreshAsync();
        w.Mac.Put(w.GroupPath(w.Mac), w.Mac.Read(w.GroupPath(w.Mac))!.Replace("- Now: c", "- Now: c (fixed on the home)", StringComparison.Ordinal));
        await store.RefreshAsync();

        // When
        w.Online["lin"] = true;
        await store.RefreshAsync();

        // Then
        Assert.Contains("- Now: c (fixed on the home)", w.Mac.Read(w.GroupPath(w.Mac)), StringComparison.Ordinal);
        Assert.Contains("- Now: c (fixed on the home)", w.Lin.Read(w.GroupPath(w.Lin)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Given_a_folder_in_the_store_that_isnt_a_group_id_When_discovered_Then_it_is_ignored()
    {
        var w = new StoreWorld();
        var store = await w.SeededAsync();
        w.Win.Put(StorePaths.Join(w.Win.Home, "mercury", "groups", "Not_Valid", "group.md"), StoreWorld.Text.Replace("group: Studio", "group: Stray", StringComparison.Ordinal));
        w.Win.Put(StorePaths.Join(w.Win.Home, "mercury", "groups", "Not_Valid", "meta.json"), new GroupMeta("Not_Valid", 9, "", "", null, null, new Dictionary<string, string>()).ToText());

        await store.RefreshAsync();

        Assert.Equal([StoreWorld.Id], store.Groups.Select(g => g.Id));
    }

    [Fact]
    public async Task Given_a_new_group_When_created_Then_the_home_holds_rev_1_with_id_and_home_and_each_member_machine_a_mirror()
    {
        // Given
        var w = new StoreWorld();

        // When
        var store = await w.SeededAsync();

        // Then
        var home = w.Mac.Read(w.GroupPath(w.Mac))!;
        Assert.Contains("id: studio-abc123\n", home, StringComparison.Ordinal);
        Assert.Contains("home: mac\n", home, StringComparison.Ordinal);
        Assert.Equal(1, w.Meta(w.Mac).Rev);
        Assert.Equal("Mercury on mac", w.Meta(w.Mac).InstanceName);
        Assert.Equal(home, w.Win.Read(w.GroupPath(w.Win)));
        Assert.Equal(home, w.Lin.Read(w.GroupPath(w.Lin)));
        Assert.Equal(@"C:\Users\person\AppData\Local\hermes\mercury\groups\studio-abc123\group.md", w.GroupPath(w.Win));
        var g = Assert.Single(store.Groups);
        Assert.True(g.Editable);
        Assert.Equal(("mac", "local", 1), (g.Home, g.HomeMachineId, g.Rev));
    }

    [Fact]
    public async Task Given_one_member_machine_offline_When_a_write_lands_Then_the_rev_goes_up_and_only_online_members_get_the_copy()
    {
        // Given
        var w = new StoreWorld();
        var store = await w.SeededAsync();
        w.Online["lin"] = false;
        await store.RefreshAsync();

        // When
        var result = await store.EditAsync(StoreWorld.Id, t => GroupFileEditor.SetHeader(t, "Studio", "Ship it soon.", null), "settings", "Goal changed");

        // Then
        Assert.True(result.Ok, result.Refusal);
        Assert.Equal(2, w.Meta(w.Mac).Rev);
        Assert.Contains("goal: Ship it soon.", w.Mac.Read(w.GroupPath(w.Mac)), StringComparison.Ordinal);
        Assert.Equal(w.Mac.Read(w.GroupPath(w.Mac)), w.Win.Read(w.GroupPath(w.Win)));
        Assert.Equal(2, w.Meta(w.Win).Rev);
        Assert.Equal(1, w.Meta(w.Lin).Rev);
        Assert.DoesNotContain("soon", w.Lin.Read(w.GroupPath(w.Lin)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Given_a_stale_mirror_When_its_machine_answers_again_Then_a_sync_brings_it_up_to_date_without_a_new_rev()
    {
        // Given
        var w = new StoreWorld();
        var store = await w.SeededAsync();
        w.Online["lin"] = false;
        await store.RefreshAsync();
        await store.EditAsync(StoreWorld.Id, t => GroupFileEditor.SetHeader(t, "Studio", "Ship it soon.", null), "settings");

        // When
        w.Online["lin"] = true;
        await store.RefreshAsync();

        // Then
        Assert.Equal(w.Mac.Read(w.GroupPath(w.Mac)), w.Lin.Read(w.GroupPath(w.Lin)));
        Assert.Equal(2, w.Meta(w.Lin).Rev);
        Assert.Equal(2, w.Meta(w.Mac).Rev);
        Assert.Empty(store.Find(StoreWorld.Id)!.StaleMachines);
    }

    [Fact]
    public async Task Given_another_Mercury_wrote_the_home_since_this_one_read_it_When_this_one_writes_Then_it_is_refused_with_who_and_nothing_is_overwritten()
    {
        // Given
        var w = new StoreWorld();
        var mine = await w.SeededAsync();
        var other = w.Store("i-b", "Mercury on desk");
        await other.RefreshAsync();
        Assert.True((await other.EditAsync(StoreWorld.Id, t => GroupFileEditor.SetHeader(t, "Studio", "Theirs.", null), "settings")).Ok);
        w.Now += TimeSpan.FromMinutes(3);

        // When
        var result = await mine.EditAsync(StoreWorld.Id, t => GroupFileEditor.SetHeader(t, "Studio", "Mine.", null), "settings");

        // Then
        Assert.False(result.Ok);
        Assert.Equal("Mercury on desk", result.Conflict!.By);
        Assert.StartsWith("Changed by Mercury on desk 3 min ago: reload", result.Refusal, StringComparison.Ordinal);
        Assert.Contains("goal: Theirs.", w.Mac.Read(w.GroupPath(w.Mac)), StringComparison.Ordinal);
        Assert.Equal(2, w.Meta(w.Mac).Rev);
        Assert.NotNull(mine.Conflict(StoreWorld.Id));

        // And after a reload the same change lands on top of theirs
        await mine.ReloadAsync(StoreWorld.Id);
        Assert.Null(mine.Conflict(StoreWorld.Id));
        Assert.True((await mine.EditAsync(StoreWorld.Id, t => GroupFileEditor.SetHeader(t, "Studio", "Mine.", null), "settings")).Ok);
        Assert.Equal(3, w.Meta(w.Mac).Rev);
    }

    [Fact]
    public async Task Given_the_home_file_was_edited_outside_Mercury_When_writing_Then_the_moved_stamp_refuses_it()
    {
        // Given
        var w = new StoreWorld();
        var store = await w.SeededAsync();
        w.Mac.Put(w.GroupPath(w.Mac), w.Mac.Read(w.GroupPath(w.Mac))!.Replace("Be brief.", "Be very brief.", StringComparison.Ordinal));

        // When
        var result = await store.EditAsync(StoreWorld.Id, t => GroupFileEditor.SetHeader(t, "Studio", "Mine.", null), "settings");

        // Then
        Assert.False(result.Ok);
        Assert.Contains("outside Mercury", result.Refusal, StringComparison.Ordinal);
        Assert.Contains("Be very brief.", w.Mac.Read(w.GroupPath(w.Mac)), StringComparison.Ordinal);
        Assert.Equal(1, w.Meta(w.Mac).Rev);
    }

    [Fact]
    public async Task Given_a_bot_edited_its_own_section_and_more_on_its_mirror_When_synced_Then_only_its_section_reaches_the_home_and_the_other_mirrors()
    {
        // Given
        var w = new StoreWorld();
        var store = await w.SeededAsync();
        var mirror = w.Win.Read(w.GroupPath(w.Win))!
            .Replace("- Now: b", "- Now: testing the Windows build", StringComparison.Ordinal)
            .Replace("- Now: a", "- Now: hijacked", StringComparison.Ordinal)
            .Replace("Be brief.", "Be long.", StringComparison.Ordinal);
        w.Win.Put(w.GroupPath(w.Win), mirror);

        // When
        await store.RefreshAsync();

        // Then
        var home = w.Mac.Read(w.GroupPath(w.Mac))!;
        Assert.Contains("- Now: testing the Windows build", home, StringComparison.Ordinal);
        Assert.Contains("- Now: a\n", home, StringComparison.Ordinal);
        Assert.Contains("Be brief.", home, StringComparison.Ordinal);
        Assert.Equal(2, w.Meta(w.Mac).Rev);
        Assert.Equal(home, w.Lin.Read(w.GroupPath(w.Lin)));
        Assert.Equal(home, w.Win.Read(w.GroupPath(w.Win)));
        Assert.Contains("testing the Windows build", store.Find(StoreWorld.Id)!.Text, StringComparison.Ordinal);

        // And a second sync has nothing to take
        await store.RefreshAsync();
        Assert.Equal(2, w.Meta(w.Mac).Rev);
    }

    [Fact]
    public async Task Given_a_bot_edit_not_synced_yet_When_the_person_saves_Then_the_write_keeps_the_bots_section()
    {
        // Given
        var w = new StoreWorld();
        var store = await w.SeededAsync();
        w.Lin.Put(w.GroupPath(w.Lin), w.Lin.Read(w.GroupPath(w.Lin))!.Replace("- Now: c", "- Now: linux done", StringComparison.Ordinal));

        // When
        Assert.True((await store.EditAsync(StoreWorld.Id, t => GroupFileEditor.SetHeader(t, "Studio", "Mine.", null), "settings")).Ok);

        // Then
        var home = w.Mac.Read(w.GroupPath(w.Mac))!;
        Assert.Contains("goal: Mine.", home, StringComparison.Ordinal);
        Assert.Contains("- Now: linux done", home, StringComparison.Ordinal);
        Assert.Equal(home, w.Lin.Read(w.GroupPath(w.Lin)));
    }

    [Fact]
    public async Task Given_the_home_is_offline_When_read_Then_the_freshest_mirror_is_shown_read_only_and_writes_are_refused()
    {
        // Given: the Linux machine was away for the second write, so its copy is still rev 1
        var w = new StoreWorld();
        var store = await w.SeededAsync();
        w.Online["lin"] = false;
        await store.RefreshAsync();
        await store.EditAsync(StoreWorld.Id, t => GroupFileEditor.SetHeader(t, "Studio", "Rev two.", null), "settings");

        // When: the home goes away as the Linux machine comes back
        w.Online["local"] = false;
        w.Online["lin"] = true;
        await store.RefreshAsync();
        var g = store.Find(StoreWorld.Id)!;
        var write = await store.EditAsync(StoreWorld.Id, t => GroupFileEditor.SetHeader(t, "Studio", "x", null), "settings");

        // Then
        Assert.False(g.Editable);
        Assert.StartsWith("Home (mac) offline", g.ReadOnly, StringComparison.Ordinal);
        Assert.Equal(("win", 2), (g.SourceMachineId, g.Rev));
        Assert.Contains("Rev two.", g.Text, StringComparison.Ordinal);
        Assert.False(write.Ok);
        Assert.Equal(g.ReadOnly, write.Refusal);
    }

    [Fact]
    public async Task Given_the_home_is_offline_When_another_machine_is_made_home_Then_it_holds_the_group_with_a_higher_rev_and_the_old_home_becomes_a_mirror_on_return()
    {
        // Given
        var w = new StoreWorld();
        var store = await w.SeededAsync();
        w.Online["local"] = false;
        await store.RefreshAsync();

        // When
        var result = await store.MakeHomeAsync(StoreWorld.Id, "win");

        // Then
        Assert.True(result.Ok, result.Refusal);
        var g = store.Find(StoreWorld.Id)!;
        Assert.True(g.Editable);
        Assert.Equal(("win", "win", 2), (g.Home, g.HomeMachineId, g.Rev));
        Assert.Contains("home: win\n", w.Win.Read(w.GroupPath(w.Win)), StringComparison.Ordinal);
        Assert.Equal(2, w.Meta(w.Win).HomeSinceRev);
        Assert.Equal(w.Win.Read(w.GroupPath(w.Win)), w.Lin.Read(w.GroupPath(w.Lin)));
        Assert.Contains("home: mac\n", w.Mac.Read(w.GroupPath(w.Mac)), StringComparison.Ordinal);

        // And when the old home is back it is a stale mirror, not a rival
        w.Online["local"] = true;
        await store.RefreshAsync();
        g = store.Find(StoreWorld.Id)!;
        Assert.Null(g.SplitBrain);
        Assert.Equal("win", g.Home);
        Assert.Contains("home: win\n", w.Mac.Read(w.GroupPath(w.Mac)), StringComparison.Ordinal);
        Assert.Equal(2, w.Meta(w.Mac).Rev);
    }

    [Theory]
    [InlineData(3, "i-z", "win")]
    [InlineData(4, "i-z", "mac")]
    [InlineData(3, "i-0", "mac")]
    public async Task Given_two_machines_both_claim_home_When_read_Then_the_higher_rev_wins_a_tie_goes_to_the_lower_instance_and_a_banner_shows(int macRev, string macInstance, string winner)
    {
        // Given: win was made home (rev 2) while the Mac was away, then edited (rev 3); meanwhile someone wrote the Mac's copy
        var w = new StoreWorld();
        var store = await w.SeededAsync();
        w.Online["local"] = false;
        await store.RefreshAsync();
        await store.MakeHomeAsync(StoreWorld.Id, "win");
        await store.EditAsync(StoreWorld.Id, t => GroupFileEditor.SetHeader(t, "Studio", "Win side.", null), "settings");
        w.Mac.Put(w.GroupPath(w.Mac), w.Mac.Read(w.GroupPath(w.Mac))!.Replace("goal: Ship it.", "goal: Mac side.", StringComparison.Ordinal));
        var macMeta = w.Meta(w.Mac) with { Rev = macRev, InstanceId = macInstance, InstanceName = "Mercury on lost" };
        w.Mac.Put(w.MetaPath(w.Mac), macMeta.ToText());
        var macBefore = w.Mac.Read(w.GroupPath(w.Mac));

        // When
        w.Online["local"] = true;
        await store.RefreshAsync();

        // Then
        var g = store.Find(StoreWorld.Id)!;
        Assert.Equal(winner, g.Home);
        Assert.NotNull(g.SplitBrain);
        Assert.Contains("claim to be this group's home", g.SplitBrain, StringComparison.Ordinal);
        Assert.Contains(winner == "win" ? "Win side." : "Mac side.", g.Text, StringComparison.Ordinal);
        if (winner == "win") Assert.Equal(macBefore, w.Mac.Read(w.GroupPath(w.Mac)));

        // And making the winner home again settles it: the rival becomes a mirror and the banner goes
        Assert.True((await store.MakeHomeAsync(StoreWorld.Id, winner == "win" ? "win" : "local")).Ok);
        g = store.Find(StoreWorld.Id)!;
        Assert.Null(g.SplitBrain);
        Assert.Equal(w.Mac.Read(w.GroupPath(w.Mac)), w.Win.Read(w.GroupPath(w.Win)));
    }

    [Fact]
    public async Task Given_a_group_on_every_machine_When_discovered_Then_it_is_listed_once_and_each_machine_reports_its_store()
    {
        // Given
        var w = new StoreWorld();
        var store = await w.SeededAsync();
        var empty = new MemoryMachineFiles("/home/other/.hermes");
        var withEmpty = new HermesGroupStore(() => [.. w.Machines, new StoreMachine("far", "far", "far", false, true, empty), new StoreMachine("gone", "gone", "gone", false, false, empty)],
            () => new InstanceIdentity("i-a", "Mercury on mac"), () => w.Now);

        // When
        await withEmpty.RefreshAsync();

        // Then
        var g = Assert.Single(withEmpty.Groups);
        Assert.Equal(["lin", "local", "win"], g.CopyMachines.Order(StringComparer.Ordinal));
        Assert.Equal(1, w.Lin.Paths.Count(p => p.EndsWith("group.md", StringComparison.Ordinal)));
        var states = withEmpty.Machines.Select(m => $"{m.MachineId}:{m.State}:{m.Groups}").ToList();
        Assert.Equal(["local:Ok:1", "win:Ok:1", "lin:Ok:1", "far:NoStore:0", "gone:Offline:0"], states);
    }

    [Fact]
    public async Task Given_old_folder_groups_When_imported_Then_each_gets_an_id_and_its_leaders_machine_as_home_and_is_written_home_first_then_mirrors()
    {
        // Given
        var w = new StoreWorld();
        var store = w.Store();
        await store.RefreshAsync();
        var noLeader = StoreWorld.Text.Replace("leader: Ann\n", "", StringComparison.Ordinal).Replace("group: Studio", "group: Lab", StringComparison.Ordinal)
            .Replace("    machine: mac\n", "    machine: lin2\n", StringComparison.Ordinal);
        var tails = new Queue<string>(["abc123", "def456"]);

        // When
        var plan = await store.PlanImportAsync([("studio", StoreWorld.Text), ("lab", noLeader.Replace("machine: lin2", "machine: win", StringComparison.Ordinal))], tails.Dequeue);
        var results = await store.ImportAsync(plan);

        // Then
        Assert.Equal(["studio-abc123", "lab-def456"], plan.Select(p => p.Id));
        Assert.Equal(("local", "mac"), (plan[0].HomeMachineId, plan[0].HomeLabel));
        Assert.Equal(("win", "win"), (plan[1].HomeMachineId, plan[1].HomeLabel));
        Assert.Equal(["This device", "win", "lin"], plan[0].Writes.Select(x => x.Machine));
        Assert.Equal(@"C:\Users\person\AppData\Local\hermes\mercury\groups\studio-abc123\group.md", plan[0].Writes[1].Path);
        Assert.All(results, r => Assert.Null(r.Problem));
        Assert.Equal(1, w.Meta(w.Mac).Rev);
        Assert.Equal("studio", w.Meta(w.Mac).ImportedFrom);
        Assert.Equal(["lab", "studio"], store.Groups.Select(g => g.Key).Order(StringComparer.Ordinal));
        Assert.Contains("home: win\n", w.Win.Read(StorePaths.GroupFile(w.Win.Home, "lab-def456")), StringComparison.Ordinal);

        // And a second plan skips what is already in the store
        var again = await store.PlanImportAsync([("studio", StoreWorld.Text)]);
        Assert.Equal("already imported", Assert.Single(again).Problem);
        Assert.Contains("studio", store.ImportedKeys);
    }

    [Fact]
    public async Task Given_an_import_whose_home_is_offline_When_planned_Then_it_is_listed_with_the_reason_and_nothing_is_written()
    {
        // Given
        var w = new StoreWorld();
        w.Online["local"] = false;
        var store = w.Store();

        // When
        var plan = await store.PlanImportAsync([("studio", StoreWorld.Text)], () => "abc123");
        await store.ImportAsync(plan);

        // Then
        Assert.Contains("offline", Assert.Single(plan).Problem, StringComparison.Ordinal);
        Assert.Empty(w.Win.Paths);
        Assert.Empty(w.Lin.Paths);
    }

    [Fact]
    public async Task Given_a_store_group_When_its_rules_are_pushed_Then_each_member_is_told_the_board_path_on_its_own_machine()
    {
        // Given
        var w = new StoreWorld();
        var store = await w.SeededAsync();
        var souls = new Dictionary<(string, string), string>();
        var soulStore = new MemorySouls(souls);
        var group = store.Find(StoreWorld.Id)!.Group!;
        var targets = group.Members.Select(m => new SoulTarget($"{m.Profile}@{m.Machine}", m.Name, m.Profile, m.Machine == "mac" ? "local" : m.Machine, m.Machine, true)).ToList();
        string RulesFor(SoulTarget t) => StoreRules.For("Be brief.", store.BoardPath(StoreWorld.Id, t.HostId), t.MemberName);

        // When
        var checks = await RulesPush.CheckAsync(targets, soulStore, "studio", RulesFor);
        await RulesPush.ApplyAsync(checks, soulStore, "studio", RulesFor);

        // Then
        Assert.Contains("Your board is `/Users/person/.hermes/mercury/groups/studio-abc123/group.md` (on your own machine). Edit only your own section there (`### Ann`)", souls[("local", "ann")], StringComparison.Ordinal);
        Assert.Contains(@"Your board is `C:\Users\person\AppData\Local\hermes\mercury\groups\studio-abc123\group.md`", souls[("win", "bo")], StringComparison.Ordinal);
        Assert.Contains("`### Bo`", souls[("win", "bo")], StringComparison.Ordinal);
        Assert.Contains("/home/person/.hermes/mercury/groups/studio-abc123/group.md", souls[("lin", "cy")], StringComparison.Ordinal);
        Assert.All(await RulesPush.CheckAsync(targets, soulStore, "studio", RulesFor), c => Assert.Equal(SoulBlockState.Current, c.State));
    }

    private sealed class MemorySouls(Dictionary<(string, string), string> souls) : ISoulStore
    {
        public Task<string> ReadAsync(string hostId, string profile, CancellationToken ct) => Task.FromResult(souls.GetValueOrDefault((hostId, profile), "I am a bot.\n"));

        public Task WriteAsync(string hostId, string profile, string text, CancellationToken ct)
        {
            souls[(hostId, profile)] = text;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Given_writes_and_a_logged_action_When_the_activity_is_read_Then_it_lists_them_newest_first_with_the_instance()
    {
        // Given
        var w = new StoreWorld();
        var store = await w.SeededAsync();
        w.Now += TimeSpan.FromMinutes(1);
        await store.EditAsync(StoreWorld.Id, t => GroupFileEditor.SetHeader(t, "Studio", "Mine.", null), "settings", "Goal changed");
        w.Now += TimeSpan.FromMinutes(1);

        // When
        Assert.Null(await store.LogAsync(StoreWorld.Id, "rules-push", "Rules pushed to 3 members"));
        var activity = await store.ActivityAsync(StoreWorld.Id);

        // Then
        Assert.Equal(["rules-push", "settings", "create"], activity.Select(a => a.Action));
        Assert.Equal("Goal changed", activity[1].Detail);
        Assert.All(activity, a => Assert.Equal("Mercury on mac", a.Instance));
    }
}
