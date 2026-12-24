using Mercury.Core.Groups;
using Mercury.Core.Groups.Store;

namespace Mercury.Tests;

/// <summary>The permanent agent id (<c>&lt;profile home&gt;/mercury/agent-id.json</c>) and following a member through a profile rename.</summary>
public class AgentIdTests
{
    private const string Fixed = "0f8e4b2a-1111-4222-8333-944455556666";

    private static string Home(MemoryMachineFiles m, string profile) => profile == "default" ? m.Home : StorePaths.Join(m.Home, "profiles", profile);

    private static void Agents(MemoryMachineFiles m, params string[] profiles) =>
        m.Agents = [.. profiles.Prepend("default").Distinct().Select(p => new MachineAgent(p, Home(m, p)))];

    private static void GiveId(MemoryMachineFiles m, string profile, string id) => m.Put(AgentIdFile.Path(Home(m, profile)), AgentIdFile.Text(id));

    // ---- the group file ----

    [Fact]
    public void Given_a_member_with_an_agent_id_When_parsed_Then_the_id_is_read()
    {
        // When
        var group = GroupFileParser.Parse("---\ngroup: G\nmembers:\n  - profile: desk\n    machine: Tower\n    reach: tower/desk\n    agent_id: " + Fixed + "\n---\n", "g.md").Group!;

        // Then
        Assert.Equal(Fixed, group.Members[0].AgentId);
    }

    [Fact]
    public void Given_a_member_with_an_id_When_added_Then_its_agent_id_line_is_written_after_the_reach_and_no_name()
    {
        // When
        var text = GroupFileEditor.AddMember("---\ngroup: G\nmembers: []\n---\n\nrules\n", new GroupMember("desk", "Tower", [], "tower/desk") { AgentId = Fixed }, addBoardSection: false);

        // Then
        Assert.Equal("---\ngroup: G\nmembers:\n  - profile: desk\n    machine: Tower\n    tags: []\n    reach: tower/desk\n    agent_id: " + Fixed + "\n---\n\nrules\n", text);
    }

    // ---- the id file ----

    [Fact]
    public async Task Given_an_agent_without_an_id_file_When_its_id_is_ensured_Then_one_is_written_in_its_own_home()
    {
        // Given
        var m = new MemoryMachineFiles("/home/tower/.hermes");

        // When
        var (id, created) = await AgentIdFile.EnsureAsync(m, Home(m, "desk"), () => Fixed);

        // Then
        Assert.Equal((Fixed, true), (id, created));
        Assert.Equal("{\"id\":\"" + Fixed + "\"}\n", m.Read(StorePaths.Join(m.Home, "profiles", "desk", "mercury", "agent-id.json")));
    }

    [Fact]
    public async Task Given_an_agent_that_has_an_id_When_its_id_is_ensured_Then_that_id_is_used_and_nothing_is_written()
    {
        // Given
        var m = new MemoryMachineFiles("/home/tower/.hermes");
        GiveId(m, "desk", "aaaaaaaa-0000-4000-8000-000000000001");
        var writes = m.Writes.Count;

        // When
        var (id, created) = await AgentIdFile.EnsureAsync(m, Home(m, "desk"), () => Fixed);

        // Then
        Assert.Equal(("aaaaaaaa-0000-4000-8000-000000000001", false), (id, created));
        Assert.Equal(writes, m.Writes.Count);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"other\": 1}")]
    [InlineData("{\"id\": \"has spaces in it\"}")]
    public async Task Given_an_id_file_Mercury_cant_read_When_its_id_is_ensured_Then_it_is_never_overwritten(string text)
    {
        // Given
        var m = new MemoryMachineFiles("/home/tower/.hermes");
        m.Put(AgentIdFile.Path(Home(m, "desk")), text);
        m.Fail = (op, _) => op is "mkdir" or "write" ? "nothing may be written" : null;

        // When
        var (id, created) = await AgentIdFile.EnsureAsync(m, Home(m, "desk"), () => Fixed);

        // Then
        Assert.Equal((null, false), (id, created));
        Assert.Equal(text, m.Read(AgentIdFile.Path(Home(m, "desk"))));
        Assert.Empty(m.Writes);
    }

    /// <summary>A machine where another Mercury's id lands right after this one's write (the last writer wins).</summary>
    private sealed class RacingFiles(MemoryMachineFiles inner, string rival) : IMachineFiles
    {
        public Task<string> HomeAsync(CancellationToken ct = default) => inner.HomeAsync(ct);
        public Task<FileStat?> StatAsync(string path, CancellationToken ct = default) => inner.StatAsync(path, ct);
        public Task<string?> ReadTextAsync(string path, CancellationToken ct = default) => inner.ReadTextAsync(path, ct);
        public async Task WriteTextAsync(string path, string content, CancellationToken ct = default)
        {
            await inner.WriteTextAsync(path, content, ct);
            inner.Put(path, AgentIdFile.Text(rival));
        }
        public Task MkdirAsync(string path, CancellationToken ct = default) => inner.MkdirAsync(path, ct);
        public Task DeleteAsync(string path, bool recursive, CancellationToken ct = default) => inner.DeleteAsync(path, recursive, ct);
        public Task<IReadOnlyList<FileEntry>?> ListAsync(string path, CancellationToken ct = default) => inner.ListAsync(path, ct);
    }

    [Fact]
    public async Task Given_another_Mercury_writing_the_id_at_the_same_time_When_ensured_Then_the_id_that_landed_is_used()
    {
        // Given
        var m = new MemoryMachineFiles("/home/tower/.hermes");
        var files = new RacingFiles(m, "bbbbbbbb-0000-4000-8000-0000000000bb");

        // When
        var (id, created) = await AgentIdFile.EnsureAsync(files, Home(m, "desk"), () => Fixed);

        // Then
        Assert.Equal(("bbbbbbbb-0000-4000-8000-0000000000bb", false), (id, created));
    }

    [Fact]
    public async Task Given_a_windows_home_When_the_id_file_is_written_Then_its_path_uses_backslashes()
    {
        // Given
        var m = new MemoryMachineFiles(@"C:\hermes");

        // When
        await AgentIdFile.EnsureAsync(m, @"C:\hermes\profiles\desk", () => Fixed);

        // Then
        Assert.Equal(@"C:\hermes\profiles\desk\mercury\agent-id.json", Assert.Single(m.Writes));
    }

    // ---- following members ----

    private static StoreMachine Machine(MemoryMachineFiles m, bool online = true) => new("tower", "Tower", "Tower", false, online, m);

    private static GroupFile Group(string members) => GroupFileParser.Parse("---\ngroup: G\nmembers:\n" + members + "---\n", "g.md").Group!;

    [Fact]
    public async Task Given_a_member_without_an_id_whose_agent_is_there_When_checked_Then_its_agent_gets_an_id_to_write_into_the_group()
    {
        // Given
        var m = new MemoryMachineFiles("/home/tower/.hermes");
        Agents(m, "desk");

        // When
        var link = Assert.Single(await MemberLinks.CheckAsync(Group("  - profile: desk\n    machine: Tower\n"), [Machine(m)], () => Fixed));

        // Then
        Assert.Equal((MemberLinkKind.SetId, Fixed, "desk", true), (link.Kind, link.AgentId, link.Profile, link.Created));
        Assert.Equal(Fixed, AgentIdFile.Parse(m.Read(AgentIdFile.Path(Home(m, "desk")))));
    }

    [Fact]
    public async Task Given_a_member_whose_profile_holds_its_id_When_checked_Then_nothing_is_to_do_and_nothing_is_written()
    {
        // Given
        var m = new MemoryMachineFiles("/home/tower/.hermes");
        Agents(m, "desk");
        GiveId(m, "desk", Fixed);

        // When
        var link = Assert.Single(await MemberLinks.CheckAsync(Group($"  - profile: desk\n    machine: Tower\n    agent_id: {Fixed}\n"), [Machine(m)]));

        // Then
        Assert.Equal(MemberLinkKind.Ok, link.Kind);
        Assert.Empty(m.Writes);
    }

    [Fact]
    public async Task Given_a_member_whose_profile_was_renamed_When_checked_Then_it_is_found_by_its_id_under_the_new_name()
    {
        // Given: Hermes moved profiles/desk to profiles/studio-desk, the id file with it
        var m = new MemoryMachineFiles("/home/tower/.hermes");
        Agents(m, "studio-desk", "other");
        GiveId(m, "other", "bbbbbbbb-0000-4000-8000-000000000002");
        GiveId(m, "studio-desk", Fixed);

        // When
        var link = Assert.Single(await MemberLinks.CheckAsync(Group($"  - profile: desk\n    machine: Tower\n    agent_id: {Fixed}\n"), [Machine(m)]));

        // Then
        Assert.Equal((MemberLinkKind.Relink, "studio-desk", Fixed), (link.Kind, link.Profile, link.AgentId));
        Assert.Empty(m.Writes);
    }

    [Fact]
    public async Task Given_a_member_whose_old_name_now_holds_another_agent_When_checked_Then_it_follows_its_own_id()
    {
        // Given: desk was renamed, and a new agent was made under the old name
        var m = new MemoryMachineFiles("/home/tower/.hermes");
        Agents(m, "desk", "studio-desk");
        GiveId(m, "desk", "cccccccc-0000-4000-8000-000000000003");
        GiveId(m, "studio-desk", Fixed);

        // When
        var link = Assert.Single(await MemberLinks.CheckAsync(Group($"  - profile: desk\n    machine: Tower\n    agent_id: {Fixed}\n"), [Machine(m)]));

        // Then
        Assert.Equal((MemberLinkKind.Relink, "studio-desk"), (link.Kind, link.Profile));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Given_a_member_whose_agent_is_nowhere_on_its_machine_When_checked_Then_it_is_not_found(bool hadId)
    {
        // Given
        var m = new MemoryMachineFiles("/home/tower/.hermes");
        Agents(m, "other");
        GiveId(m, "other", "dddddddd-0000-4000-8000-000000000004");

        // When
        var link = Assert.Single(await MemberLinks.CheckAsync(Group("  - profile: desk\n    machine: Tower\n" + (hadId ? $"    agent_id: {Fixed}\n" : "")), [Machine(m)], () => Fixed));

        // Then
        Assert.Equal(MemberLinkKind.NotFound, link.Kind);
        Assert.Empty(m.Writes);
    }

    [Fact]
    public async Task Given_a_member_whose_profile_lost_its_id_file_and_nobody_else_has_the_id_When_checked_Then_the_id_is_written_back()
    {
        // Given
        var m = new MemoryMachineFiles("/home/tower/.hermes");
        Agents(m, "desk");

        // When
        var link = Assert.Single(await MemberLinks.CheckAsync(Group($"  - profile: desk\n    machine: Tower\n    agent_id: {Fixed}\n"), [Machine(m)], () => "never-used"));

        // Then
        Assert.Equal(MemberLinkKind.Ok, link.Kind);
        Assert.Equal(Fixed, AgentIdFile.Parse(m.Read(AgentIdFile.Path(Home(m, "desk")))));
    }

    [Fact]
    public async Task Given_an_offline_machine_When_checked_Then_nothing_is_concluded_and_nothing_is_read()
    {
        // Given
        var m = new MemoryMachineFiles("/home/tower/.hermes") { Fail = (op, _) => $"asked {op}" };
        Agents(m, "other");

        // When
        var link = Assert.Single(await MemberLinks.CheckAsync(Group($"  - profile: desk\n    machine: Tower\n    agent_id: {Fixed}\n"), [Machine(m, online: false)]));

        // Then
        Assert.Equal(MemberLinkKind.Unknown, link.Kind);
    }

    [Fact]
    public async Task Given_a_machine_that_lists_no_agents_When_checked_Then_nothing_is_concluded()
    {
        // Given: the machine answers but can't say who its agents are (or a call fails)
        var silent = new MemoryMachineFiles("/home/tower/.hermes");
        var empty = new MemoryMachineFiles("/home/tower/.hermes") { Agents = [] };
        var failing = new MemoryMachineFiles("/home/tower/.hermes") { Fail = (op, _) => op == "agents" ? "refused" : null };
        Agents(failing, "other");

        // When
        var a = Assert.Single(await MemberLinks.CheckAsync(Group("  - profile: desk\n    machine: Tower\n"), [Machine(silent)]));
        var b = Assert.Single(await MemberLinks.CheckAsync(Group("  - profile: desk\n    machine: Tower\n"), [Machine(failing)]));
        var c = Assert.Single(await MemberLinks.CheckAsync(Group("  - profile: desk\n    machine: Tower\n"), [Machine(empty)]));

        // Then
        Assert.Equal((MemberLinkKind.Unknown, MemberLinkKind.Unknown, MemberLinkKind.Unknown), (a.Kind, b.Kind, c.Kind));
        Assert.Empty(silent.Writes);
    }

    // ---- the group file follows ----

    private const string Crew = "---\ngroup: Crew\nleader: Desk bot\ntask_board:\n  kind: vikunja\n  url: https://board.example.test\n  project: 3\n  users:\n    desk@Tower: bot-desk\n    ops@Laptop: bot-ops\nmembers:\n  - name: Desk bot\n    profile: desk\n    machine: Tower\n    tags: [linux]\n    reach: tower/desk\n  - name: Ops\n    profile: ops\n    machine: Laptop\n    reach: laptop/ops\n---\n\nBe kind.\n\n<!-- collab-options -->\n## Group options\n- Leader: Desk bot. Ask them first about priorities, and tell them when you finish something the others depend on.\n<!-- /collab-options -->\n";

    [Fact]
    public void Given_a_renamed_member_When_its_identity_is_set_Then_profile_reach_id_board_account_and_leader_follow_and_its_name_line_goes()
    {
        // When
        var text = GroupFileEditor.SetMemberIdentity(Crew, "desk", "Tower", "studio-desk", Fixed);

        // Then
        var group = GroupFileParser.Parse(text, "crew.md").Group!;
        var m = group.Members[0];
        Assert.Equal(("studio-desk", "tower/studio-desk", Fixed, (string?)null), (m.Profile, m.Reach, m.AgentId, m.LegacyName));
        Assert.Equal(["linux"], m.Tags);
        Assert.Contains("  - profile: studio-desk\n    machine: Tower\n    tags: [linux]\n    reach: tower/studio-desk\n    agent_id: " + Fixed + "\n", text);
        Assert.Equal("bot-desk", group.Board.UserFor("studio-desk", "Tower"));
        Assert.Null(group.Board.UserFor("desk", "Tower"));
        Assert.Equal("bot-ops", group.Board.UserFor("ops", "Laptop"));
        Assert.Equal("tower/studio-desk", group.Options.Leader);
        Assert.Contains("leader: tower/studio-desk\n", text);
        Assert.Contains("- Leader: tower/studio-desk.", text);
        Assert.Contains("  - name: Ops\n    profile: ops\n", text);
    }

    [Fact]
    public void Given_a_member_that_only_needs_its_id_When_set_Then_the_id_is_added_and_the_rest_of_its_entry_is_unchanged()
    {
        // Given
        var current = "---\ngroup: G\nmembers:\n  - profile: desk\n    machine: Tower\n    reach: tower/desk\n  - profile: ops\n    machine: Laptop\n---\nbody\n";

        // When
        var text = GroupFileEditor.SetMemberIdentity(current, "desk", "Tower", "desk", Fixed);

        // Then
        Assert.Equal(current.Replace("    reach: tower/desk\n", "    reach: tower/desk\n    agent_id: " + Fixed + "\n"), text);
        Assert.Equal(text, GroupFileEditor.SetMemberIdentity(text, "desk", "Tower", "desk", Fixed));
    }

    [Fact]
    public void Given_a_file_board_section_headed_by_the_old_name_When_the_member_is_renamed_Then_its_section_takes_the_new_reach()
    {
        // Given
        var text = "---\ngroup: G\nmembers:\n  - name: Desk bot\n    profile: desk\n    machine: Tower\n    reach: tower/desk\n---\n\n## Board\n### Desk bot\n- Now: porting\n";

        // When
        var result = GroupFileEditor.SetMemberIdentity(text, "desk", "Tower", "studio-desk", Fixed);

        // Then
        Assert.EndsWith("## Board\n### tower/studio-desk\n- Now: porting\n", result);
    }

    [Fact]
    public void Given_an_older_group_file_When_its_display_names_are_dropped_Then_names_go_and_the_leader_and_board_sections_name_reaches()
    {
        // Given
        var text = "---\ngroup: G\nleader: Desk bot\nmembers:\n  - name: Desk bot\n    profile: desk\n    machine: Tower\n    reach: tower/desk\n  -   name: Ops\n      profile: ops\n      machine: Laptop\n---\n\nRules.\n\n## Board\n### Desk bot\n- Now: x\n\n### Ops\n- Now: y\n";

        // When
        var result = GroupFileEditor.DropDisplayNames(text);

        // Then
        Assert.Equal("---\ngroup: G\nleader: tower/desk\nmembers:\n  - profile: desk\n    machine: Tower\n    reach: tower/desk\n  -   profile: ops\n      machine: Laptop\n---\n\nRules.\n\n## Board\n### tower/desk\n- Now: x\n\n### laptop/ops\n- Now: y\n", result);
        Assert.Equal(result, GroupFileEditor.DropDisplayNames(result));
    }

    // ---- the store writes what the check found, once ----

    private static async Task<(StoreWorld W, HermesGroupStore Store)> CrewAsync(string text)
    {
        var w = new StoreWorld();
        var store = w.Store();
        Assert.Null(await store.CreateAsync(text, "local", () => "abc123"));
        await store.RefreshAsync();
        return (w, store);
    }

    private static string Studio(string members) =>
        "---\ngroup: Studio\nleader: Ann\ntask_board:\n  kind: vikunja\n  url: https://board.example.test\n  project: 3\n  users:\n    bo@win: bot-bo\nmembers:\n" + members + "---\n# Rules\n\nBe brief.\n";

    [Fact]
    public async Task Given_a_member_renamed_on_its_machine_When_the_store_checks_members_Then_the_group_follows_with_one_write_and_one_activity_line()
    {
        // Given: bo on win was renamed bo-win; its id file moved with it
        var (w, store) = await CrewAsync(Studio($"  - name: Ann\n    profile: ann\n    machine: mac\n    agent_id: {Fixed}\n  - name: Bo\n    profile: bo\n    machine: win\n    reach: win/bo\n    agent_id: eeeeeeee-0000-4000-8000-000000000005\n"));
        Agents(w.Mac, "ann");
        GiveId(w.Mac, "ann", Fixed);
        Agents(w.Win, "bo-win");
        GiveId(w.Win, "bo-win", "eeeeeeee-0000-4000-8000-000000000005");
        var rev = store.Find(StoreWorld.Id)!.Rev;

        // When
        await store.ReconcileMembersAsync();

        // Then
        var g = store.Find(StoreWorld.Id)!;
        var bo = g.Group!.Members[1];
        Assert.Equal(("bo-win", "win/bo-win"), (bo.Profile, bo.Reach));
        Assert.Equal("bot-bo", g.Group.Board.UserFor("bo-win", "win"));
        Assert.Equal(rev + 1, g.Rev);
        Assert.DoesNotContain("name: ", g.Text);
        var activity = await store.ActivityAsync(StoreWorld.Id);
        Assert.Equal("win/bo was renamed win/bo-win; group updated", activity[0].Detail);
        Assert.Equal("rename", activity[0].Action);
        Assert.Equal(g.Text, w.Win.Read(StorePaths.GroupFile(w.Win.Home, StoreWorld.Id)));

        // And a second check finds nothing to do
        await store.ReconcileMembersAsync();
        Assert.Equal(rev + 1, store.Find(StoreWorld.Id)!.Rev);
    }

    [Fact]
    public async Task Given_members_without_ids_When_the_store_checks_members_Then_each_gets_one_and_the_activity_says_so_once()
    {
        // Given
        var (w, store) = await CrewAsync(Studio("  - name: Ann\n    profile: ann\n    machine: mac\n  - name: Bo\n    profile: bo\n    machine: win\n"));
        Agents(w.Mac, "ann");
        Agents(w.Win, "bo");
        var ids = new Queue<string>(["aaaaaaaa-0000-4000-8000-00000000000a", "bbbbbbbb-0000-4000-8000-00000000000b"]);

        // When
        await store.ReconcileMembersAsync(() => ids.Dequeue());
        await store.ReconcileMembersAsync(() => "never-used");

        // Then
        var g = store.Find(StoreWorld.Id)!;
        Assert.Equal(["aaaaaaaa-0000-4000-8000-00000000000a", "bbbbbbbb-0000-4000-8000-00000000000b"], g.Group!.Members.Select(m => m.AgentId));
        Assert.Equal("aaaaaaaa-0000-4000-8000-00000000000a", AgentIdFile.Parse(w.Mac.Read(AgentIdFile.Path(Home(w.Mac, "ann")))));
        Assert.Equal("mac/ann", g.Group.Options.Leader);
        var activity = await store.ActivityAsync(StoreWorld.Id);
        Assert.Single(activity, a => a.Action == "agent-id");
        Assert.Equal("Gave mac/ann, win/bo their permanent agent id", activity[0].Detail);
    }

    [Fact]
    public async Task Given_a_member_whose_agent_is_gone_When_the_store_checks_members_Then_it_is_marked_not_found_and_the_file_is_not_written()
    {
        // Given
        var (w, store) = await CrewAsync(Studio($"  - profile: ann\n    machine: mac\n    agent_id: {Fixed}\n"));
        Agents(w.Mac, "someone-else");
        var rev = store.Find(StoreWorld.Id)!.Rev;

        // When
        await store.ReconcileMembersAsync();

        // Then
        var g = store.Find(StoreWorld.Id)!;
        Assert.True(store.NotFound(StoreWorld.Id, g.Group!.Members[0]));
        Assert.Equal(rev, g.Rev);
    }

    [Fact]
    public async Task Given_the_members_machine_offline_When_the_store_checks_members_Then_nothing_is_relinked()
    {
        // Given: Bo's machine is offline (and would say its agent is gone)
        var (w, store) = await CrewAsync(Studio($"  - profile: ann\n    machine: mac\n    agent_id: {Fixed}\n  - profile: bo\n    machine: win\n    agent_id: eeeeeeee-0000-4000-8000-000000000005\n"));
        Agents(w.Mac, "ann");
        GiveId(w.Mac, "ann", Fixed);
        Agents(w.Win, "bo-win");
        GiveId(w.Win, "bo-win", "eeeeeeee-0000-4000-8000-000000000005");
        w.Online["win"] = false;
        await store.RefreshAsync();
        var rev = store.Find(StoreWorld.Id)!.Rev;

        // When
        await store.ReconcileMembersAsync();

        // Then
        var g = store.Find(StoreWorld.Id)!;
        Assert.Equal("bo", g.Group!.Members[1].Profile);
        Assert.False(store.NotFound(StoreWorld.Id, g.Group.Members[1]));
        Assert.Equal(rev, g.Rev);
    }

    [Fact]
    public async Task Given_the_groups_home_offline_When_the_store_checks_members_Then_a_rename_is_seen_but_nothing_is_written()
    {
        // Given: the home (mac) is offline; Bo on win was renamed
        var (w, store) = await CrewAsync(Studio("  - profile: ann\n    machine: mac\n  - profile: bo\n    machine: win\n    agent_id: eeeeeeee-0000-4000-8000-000000000005\n"));
        Agents(w.Win, "bo-win");
        GiveId(w.Win, "bo-win", "eeeeeeee-0000-4000-8000-000000000005");
        w.Online["local"] = false;
        await store.RefreshAsync();
        var winText = w.Win.Read(StorePaths.GroupFile(w.Win.Home, StoreWorld.Id));

        // When
        await store.ReconcileMembersAsync();

        // Then
        Assert.Equal(MemberLinkKind.Relink, store.Links(StoreWorld.Id)[1].Kind);
        Assert.Equal(winText, w.Win.Read(StorePaths.GroupFile(w.Win.Home, StoreWorld.Id)));
    }
}
