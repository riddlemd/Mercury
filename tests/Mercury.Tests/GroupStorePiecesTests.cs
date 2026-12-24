using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using Mercury.Core.Groups;
using Mercury.Core.Groups.Store;
using Mercury.Core.Shell;

namespace Mercury.Tests;

public class GroupStorePiecesTests
{
    // ---- paths ----

    [Fact]
    public void Given_a_Windows_home_When_store_paths_are_made_Then_they_use_backslashes()
    {
        var home = @"C:\Users\person\AppData\Local\hermes";
        Assert.Equal(@"C:\Users\person\AppData\Local\hermes\mercury\groups\lab-1a2b3c\group.md", StorePaths.GroupFile(home, "lab-1a2b3c"));
        Assert.Equal(@"C:\Users\person\AppData\Local\hermes\mercury\groups\lab-1a2b3c\meta.json", StorePaths.Meta(home + "\\", "lab-1a2b3c"));
        Assert.Equal(@"C:\Users\person\AppData\Local\hermes\mercury\settings.json", StorePaths.Settings(home));
        Assert.Equal('\\', StorePaths.Separator("D:"));
    }

    [Fact]
    public void Given_a_macOS_home_When_store_paths_are_made_Then_they_use_forward_slashes()
    {
        var home = "/Users/person/.hermes";
        Assert.Equal("/Users/person/.hermes/mercury/groups/lab-1a2b3c/activity.jsonl", StorePaths.Activity(home, "lab-1a2b3c"));
        Assert.Equal("/Users/person/.hermes/mercury/groups/lab-1a2b3c/lease.json", StorePaths.Lease(home + "/", "lab-1a2b3c"));
        Assert.Equal("/Users/person/.hermes/mercury/groups", StorePaths.Groups(home));
    }

    [Theory]
    [InlineData("Riftway Core", "riftway-core-0f0f0f")]
    [InlineData("  !!  ", "group-0f0f0f")]
    public void Given_a_group_name_When_an_id_is_made_Then_it_is_its_slug_and_a_random_tail(string name, string id)
    {
        Assert.Equal(id, StorePaths.NewId(name, () => "0f0f0f"));
        Assert.True(StorePaths.ValidId(id));
    }

    [Theory]
    [InlineData("ok-id", true)]
    [InlineData("Upper", false)]
    [InlineData("../up", false)]
    [InlineData("-lead", false)]
    [InlineData("", false)]
    public void Given_a_folder_name_When_checked_as_an_id_Then_only_safe_ids_pass(string id, bool ok) => Assert.Equal(ok, StorePaths.ValidId(id));

    // ---- meta, front matter ----

    [Fact]
    public void Given_a_meta_When_written_and_read_back_Then_every_field_survives()
    {
        var meta = new GroupMeta("lab-1", 7, "i-a", "Mercury on mac", new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero), "s1",
            new Dictionary<string, string> { ["bo@win"] = "abc" }, 5, "lab");
        var back = GroupMeta.Parse(meta.ToText())!;
        Assert.Equal((meta.Id, meta.Rev, meta.InstanceId, meta.InstanceName, meta.UpdatedAt, meta.GroupStamp, meta.HomeSinceRev, meta.ImportedFrom),
            (back.Id, back.Rev, back.InstanceId, back.InstanceName, back.UpdatedAt, back.GroupStamp, back.HomeSinceRev, back.ImportedFrom));
        Assert.Equal("abc", back.Boards["bo@win"]);
        Assert.Equal("Mercury on mac", JsonNode.Parse(meta.ToText())!["updated_by"]!["instance_name"]!.ToString());
        Assert.Null(GroupMeta.Parse("not json"));
    }

    [Fact]
    public void Given_a_group_file_When_store_keys_are_set_Then_id_and_home_are_added_and_nothing_else_moves()
    {
        var text = "---\r\ngroup: Studio\r\n# kept comment\r\nmembers:\r\n  - name: Ann\r\n    profile: ann\r\n    machine: mac\r\n---\r\n# Rules\r\n";
        var stored = GroupFileEditor.SetStoreKeys(text, "studio-abc123", "mac");
        Assert.Equal(text.Replace("members:\r\n", "id: studio-abc123\r\nhome: mac\r\nmembers:\r\n", StringComparison.Ordinal), stored);
        var moved = GroupFileEditor.SetStoreKeys(stored, "studio-abc123", "win");
        Assert.Equal(stored.Replace("home: mac", "home: win", StringComparison.Ordinal), moved);
        Assert.Equal(("studio-abc123", "win"), (GroupFileParser.Parse(moved, "g.md").Group!.Id, GroupFileParser.Parse(moved, "g.md").Group!.Home));
        Assert.Equal(stored, GroupFileEditor.SetStoreKeys(stored, "studio-abc123", "mac"));
        Assert.Throws<GroupEditException>(() => GroupFileEditor.SetStoreKeys(text, "../x", "mac"));
    }

    // ---- board merge ----

    private const string Home = "---\ngroup: G\nmembers: []\n---\n# Rules\n\n## Board\n### Ann\n- a\n\n### Bo\n- b\n\n## Hand-offs\n- none\n";

    [Fact]
    public void Given_a_board_When_a_section_is_read_and_replaced_Then_only_that_section_changes()
    {
        Assert.Equal("### Bo\n- b", BoardSections.Section(Home, "bo"));
        Assert.Equal("### Ann\n- a", BoardSections.Section(Home, "Ann"));
        Assert.Null(BoardSections.Section(Home, "Cy"));
        var next = BoardSections.Replace(Home, "Bo", "### Bo\n- b2\n- more");
        Assert.Equal(Home.Replace("- b\n", "- b2\n- more\n", StringComparison.Ordinal), next);
        var added = BoardSections.Replace(Home, "Cy", "### Cy\n- c");
        Assert.Contains("### Bo\n- b\n\n### Cy\n- c\n\n## Hand-offs", added, StringComparison.Ordinal);
        Assert.Equal(BoardSections.Hash("### Bo\n- b"), BoardSections.Hash("### Bo  \r\n- b\r\n"));
    }

    [Fact]
    public void Given_a_section_inside_a_code_fence_When_read_Then_it_is_not_a_heading()
    {
        var text = "---\ngroup: G\nmembers: []\n---\n## Board\n```\n### Bo\n```\n### Ann\n- a\n";
        Assert.Null(BoardSections.Section(text, "Bo"));
        Assert.Equal("### Ann\n- a", BoardSections.Section(text, "Ann"));
    }

    [Fact]
    public void Given_mirrors_with_edits_When_merged_Then_each_member_brings_only_its_own_changed_section()
    {
        // Given: Bo changed its section on its machine (and Ann's, and the rules); Ann's own mirror is unchanged; Cy was never mirrored
        var recorded = new Dictionary<string, string>
        {
            ["ann@mac2"] = BoardSections.Hash("### Ann\n- a"),
            ["bo@win"] = BoardSections.Hash("### Bo\n- b"),
        };
        var boMirror = Home.Replace("- b\n", "- b on windows\n", StringComparison.Ordinal).Replace("- a\n", "- stolen\n", StringComparison.Ordinal).Replace("# Rules", "# Other", StringComparison.Ordinal);
        var cyMirror = Home.Replace("## Hand-offs", "### Cy\n- c\n\n## Hand-offs", StringComparison.Ordinal);

        // When
        var result = BoardMerge.Merge(Home, [new("ann@mac2", "Ann", Home), new("bo@win", "Bo", boMirror), new("cy@lin", "Cy", cyMirror)], recorded);

        // Then
        Assert.Equal(["Bo"], result.Taken);
        Assert.Equal(Home.Replace("- b\n", "- b on windows\n", StringComparison.Ordinal), result.Text);
    }

    [Fact]
    public void Given_a_mirror_whose_section_equals_the_home_When_merged_Then_nothing_is_taken()
    {
        var recorded = new Dictionary<string, string> { ["bo@win"] = BoardSections.Hash("### Bo\n- old") };
        var result = BoardMerge.Merge(Home, [new("bo@win", "Bo", Home)], recorded);
        Assert.False(result.Changed);
        Assert.Same(Home, result.Text);
    }

    [Fact]
    public void Given_a_CRLF_home_When_a_section_is_merged_Then_its_line_endings_stay()
    {
        var crlf = Home.Replace("\n", "\r\n", StringComparison.Ordinal);
        var recorded = new Dictionary<string, string> { ["bo@win"] = BoardSections.Hash("### Bo\n- b") };
        var result = BoardMerge.Merge(crlf, [new("bo@win", "Bo", Home.Replace("- b\n", "- new\n", StringComparison.Ordinal))], recorded);
        Assert.Equal(crlf.Replace("- b\r\n", "- new\r\n", StringComparison.Ordinal), result.Text);
    }

    // ---- activity ----

    [Fact]
    public async Task Given_another_Mercury_appends_between_read_and_write_When_appending_Then_both_lines_are_kept()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        var path = "/h/mercury/groups/g-1/activity.jsonl";
        files.Put(path, new ActivityEntry(DateTimeOffset.UnixEpoch, "Mercury on a", "create", "made").ToLine() + "\n");
        var slipped = false;
        files.AfterRead += p =>
        {
            if (slipped || p != path) return;
            slipped = true;
            files.Put(path, files.Read(path) + new ActivityEntry(DateTimeOffset.UnixEpoch.AddMinutes(1), "Mercury on b", "rules-push", "theirs").ToLine() + "\n");
        };

        // When
        var problem = await ActivityLog.AppendAsync(files, path, new ActivityEntry(DateTimeOffset.UnixEpoch.AddMinutes(2), "Mercury on a", "send", "mine"));

        // Then
        Assert.Null(problem);
        Assert.True(slipped);
        Assert.Equal(["send", "rules-push", "create"], ActivityLog.Parse(files.Read(path)).Select(e => e.Action));
    }

    [Fact]
    public async Task Given_a_log_at_its_cap_When_appending_Then_the_oldest_line_goes()
    {
        var files = new MemoryMachineFiles("/h");
        var path = "/h/a.jsonl";
        files.Put(path, string.Concat(Enumerable.Range(0, ActivityLog.Keep).Select(i => new ActivityEntry(DateTimeOffset.UnixEpoch.AddSeconds(i), "m", "n", $"{i}").ToLine() + "\n")));
        await ActivityLog.AppendAsync(files, path, new ActivityEntry(DateTimeOffset.UnixEpoch.AddDays(1), "m", "n", "last"));
        var entries = ActivityLog.Parse(files.Read(path));
        Assert.Equal(ActivityLog.Keep, entries.Count);
        Assert.Equal("last", entries[0].Detail);
        Assert.DoesNotContain(entries, e => e.Detail == "0");
    }

    // ---- shared settings ----

    [Fact]
    public async Task Given_machines_with_a_store_When_settings_are_saved_twice_from_the_same_rev_Then_the_second_is_refused_and_the_highest_rev_wins()
    {
        // Given
        var w = new StoreWorld();
        Assert.Equal("No machine holds a group store yet.", await SharedSettings.SaveAsync(w.Machines, new CollabDefaults(), 0, new("i-a", "Mercury on mac"), w.Now));
        await w.SeededAsync();

        // When
        var first = await SharedSettings.SaveAsync(w.Machines, new CollabDefaults { MaxExchanges = "6" }, 0, new("i-a", "Mercury on mac"), w.Now);
        var second = await SharedSettings.SaveAsync(w.Machines, new CollabDefaults { MaxExchanges = "9" }, 0, new("i-b", "Mercury on desk"), w.Now);
        var read = await SharedSettings.LoadAsync(w.Machines);

        // Then
        Assert.Null(first);
        Assert.StartsWith("Changed by Mercury on mac", second, StringComparison.Ordinal);
        Assert.Equal((1, "6"), (read.Best!.Rev, read.Best.Collab.MaxExchanges));
        Assert.Equal(1, SharedSettings.Parse(w.Win.Read(StorePaths.Settings(w.Win.Home)))!.Rev);
        Assert.DoesNotContain("\"Template\"", w.Win.Read(StorePaths.Settings(w.Win.Home)), StringComparison.Ordinal);
        Assert.Null(await SharedSettings.SaveAsync(w.Machines, new CollabDefaults { MaxExchanges = "9", Leader = LeaderPolicy.FirstMember }, 1, new("i-b", "Mercury on desk"), w.Now));
        var again = await SharedSettings.LoadAsync(w.Machines);
        Assert.Equal((2, LeaderPolicy.FirstMember), (again.Best!.Rev, again.Best.Collab.Leader));

        // And an older copy left on one machine never wins the read
        w.Lin.Put(StorePaths.Settings(w.Lin.Home), SharedSettings.ToText(new SharedSettingsDoc(1, new CollabDefaults { MaxExchanges = "1" }, "Mercury on old", w.Now.AddDays(1))));
        Assert.Equal((2, "9"), ((await SharedSettings.LoadAsync(w.Machines)).Best!.Rev, (await SharedSettings.LoadAsync(w.Machines)).Best!.Collab.MaxExchanges));
    }

    // ---- instance identity ----

    [Fact]
    public void Given_a_fresh_layout_When_the_identity_is_asked_twice_across_restarts_Then_the_id_is_made_once_and_kept()
    {
        var path = Path.Combine(Path.GetTempPath(), $"mercury-identity-{Guid.NewGuid():N}", "layout.json");
        try
        {
            var first = InstanceIdentity.Ensure(new ShellLayoutStore(path), "mac");
            var second = InstanceIdentity.Ensure(new ShellLayoutStore(path), "mac");
            Assert.True(Guid.TryParse(first.Id, out _));
            Assert.Equal(first, second);
            Assert.Equal("Mercury on mac", first.Name);
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    // ---- the routes ----

    private sealed class ScriptedRest : IRestClient
    {
        public List<(string Method, string Path, JsonNode? Body)> Calls { get; } = [];
        public Func<string, string, JsonNode?, JsonNode?> Answer { get; set; } = (_, _, _) => null;

        public Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default)
        {
            Calls.Add(("GET", path, null));
            return Task.FromResult(new RestResponse(Answer("GET", path, null), null, false));
        }

        public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default)
        {
            Calls.Add((method.Method, path, body));
            return Task.FromResult(Answer(method.Method, path, body));
        }

        public void Dispose() { }
    }

    [Fact]
    public async Task Given_a_gateway_When_the_store_uses_its_file_routes_Then_it_sends_the_dashboard_routes_and_reads_their_answers()
    {
        // Given
        var rest = new ScriptedRest
        {
            Answer = (method, path, _) => path switch
            {
                "/api/profiles" => JsonNode.Parse("""{"profiles":[{"name":"bot","path":"C:\\h\\hermes\\profiles\\bot"},{"name":"default","path":"C:\\h\\hermes"}]}"""),
                _ when path.StartsWith("/api/fs/stat", StringComparison.Ordinal) && path.Contains("missing", StringComparison.Ordinal) => throw new GatewayRpcException("GET /api/fs/stat", 404, "File not found"),
                _ when path.StartsWith("/api/fs/stat", StringComparison.Ordinal) => JsonNode.Parse("""{"mtimeMs":1.5,"size":3,"stamp":"abc"}"""),
                _ when path.StartsWith("/api/fs/read-text", StringComparison.Ordinal) && path.Contains("big", StringComparison.Ordinal) => JsonNode.Parse("""{"text":"x","truncated":true}"""),
                _ when path.StartsWith("/api/fs/read-text", StringComparison.Ordinal) => JsonNode.Parse("""{"text":"hello","truncated":false}"""),
                _ when path.StartsWith("/api/fs/list", StringComparison.Ordinal) && path.Contains("none", StringComparison.Ordinal) => JsonNode.Parse("""{"entries":[],"error":"ENOENT"}"""),
                _ when path.StartsWith("/api/fs/list", StringComparison.Ordinal) => JsonNode.Parse("""{"entries":[{"name":"g-1","path":"C:\\h\\g-1","isDirectory":true}]}"""),
                _ => JsonNode.Parse("""{"ok":true}"""),
            },
        };
        var files = new RestMachineFiles(rest);

        // When
        var home = await files.HomeAsync();
        var stat = await files.StatAsync(@"C:\h\hermes\a b.md");
        var missing = await files.StatAsync(@"C:\h\missing");
        var text = await files.ReadTextAsync(@"C:\h\a");
        var none = await files.ListAsync(@"C:\h\none");
        var list = await files.ListAsync(@"C:\h");
        await files.MkdirAsync(@"C:\h\g-1");
        await files.WriteTextAsync(@"C:\h\g-1\group.md", "body");
        await files.DeleteAsync(@"C:\h\g-1", true);

        // Then
        Assert.Equal(@"C:\h\hermes", home);
        Assert.Equal(new FileStat("abc", 1.5, 3), stat);
        Assert.Null(missing);
        Assert.Equal("hello", text);
        Assert.Null(none);
        Assert.Equal(new FileEntry("g-1", @"C:\h\g-1", true), Assert.Single(list!));
        Assert.Contains(rest.Calls, c => c.Path == "/api/fs/stat?path=C%3A%5Ch%5Chermes%5Ca%20b.md");
        Assert.Contains(rest.Calls, c => c.Method == "POST" && c.Path == "/api/files/mkdir" && c.Body!["path"]!.ToString() == @"C:\h\g-1");
        Assert.Contains(rest.Calls, c => c.Method == "POST" && c.Path == "/api/fs/write-text" && c.Body!["content"]!.ToString() == "body");
        Assert.Contains(rest.Calls, c => c.Method == "DELETE" && c.Path == "/api/files" && c.Body!["recursive"]!.GetValue<bool>());
        await Assert.ThrowsAsync<MachineFilesException>(() => files.ReadTextAsync(@"C:\h\big"));
        await files.HomeAsync();
        Assert.Single(rest.Calls, c => c.Path == "/api/profiles");
    }

    [Fact]
    public async Task Given_a_machine_When_its_agents_are_asked_Then_each_profile_comes_with_its_home_and_every_ask_reads_fresh()
    {
        // Given
        var rest = new ScriptedRest
        {
            Answer = (_, path, _) => path == "/api/profiles"
                ? JsonNode.Parse("""{"profiles":[{"name":"bot","path":"C:\\h\\hermes\\profiles\\bot\\"},{"name":"default","path":"C:\\h\\hermes"}]}""")
                : JsonNode.Parse("""{"ok":true}"""),
        };
        var files = new RestMachineFiles(rest);

        // When
        var agents = await ((IMachineFiles)files).AgentsAsync();
        await ((IMachineFiles)files).AgentsAsync();

        // Then
        Assert.Equal([new MachineAgent("bot", @"C:\h\hermes\profiles\bot"), new MachineAgent("default", @"C:\h\hermes")], agents);
        Assert.Equal(2, rest.Calls.Count(c => c.Path == "/api/profiles"));
    }
}
