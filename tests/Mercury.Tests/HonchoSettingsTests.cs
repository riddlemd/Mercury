using System.Text.Json.Nodes;
using Mercury.Core.Groups.Store;
using Mercury.Core.Sessions;

namespace Mercury.Tests;

public class HonchoHostsTests
{
    [Theory]
    [InlineData("", "hermes")]
    [InlineData("default", "hermes")]
    [InlineData("custom", "hermes")]
    [InlineData("mercury", "hermes_mercury")]
    [InlineData("my-agent_2", "hermes_my-agent_2")]
    [InlineData("a b.c", "hermes_a_b_c")]
    [InlineData("_x_", "hermes_x")]
    [InlineData("...", "hermes_profile")]
    public void Given_a_profile_name_When_asked_for_its_host_key_Then_the_plugins_rule_applies(string profile, string key)
    {
        // Given / When
        var actual = HonchoHosts.KeyFor(profile);

        // Then
        Assert.Equal(key, actual);
    }

    [Fact]
    public void Given_a_default_host_override_When_asked_for_keys_Then_only_the_default_profile_follows_it()
    {
        // Given
        var root = JsonNode.Parse("""{"defaultHost":"hermes_main"}""")!.AsObject();

        // When
        var forDefault = HonchoHosts.KeyFor("default", root);
        var forOther = HonchoHosts.KeyFor("coder", root);

        // Then
        Assert.Equal("hermes_main", forDefault);
        Assert.Equal("hermes_coder", forOther);
    }

    private static JsonObject Root(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void Given_one_orphan_block_When_checked_Then_it_is_the_one_to_move()
    {
        // Given
        var root = Root("""{"hosts":{"hermes":{},"hermes_mercury-win":{}}}""");

        // When
        var found = HonchoHosts.Find(root, "mercury", ["default", "mercury"]);

        // Then
        Assert.Equal(("hermes_mercury-win", "hermes_mercury"), found);
    }

    [Fact]
    public void Given_the_expected_key_is_present_When_checked_Then_nothing_is_offered()
    {
        // Given
        var root = Root("""{"hosts":{"hermes_mercury":{},"hermes_old":{}}}""");

        // When
        var found = HonchoHosts.Find(root, "mercury", ["default", "mercury"]);

        // Then
        Assert.Null(found);
    }

    [Fact]
    public void Given_the_legacy_dot_form_is_present_When_checked_Then_nothing_is_offered()
    {
        // Given
        var root = Root("""{"hosts":{"hermes.mercury":{},"hermes_old":{}}}""");

        // When
        var found = HonchoHosts.Find(root, "mercury", ["default", "mercury"]);

        // Then
        Assert.Null(found);
    }

    [Fact]
    public void Given_two_orphan_blocks_When_checked_Then_nothing_is_offered()
    {
        // Given
        var root = Root("""{"hosts":{"hermes":{},"hermes_a":{},"hermes.b":{}}}""");

        // When
        var found = HonchoHosts.Find(root, "mercury", ["default", "mercury"]);

        // Then
        Assert.Null(found);
    }

    [Fact]
    public void Given_the_only_other_block_belongs_to_an_existing_profile_When_checked_Then_nothing_is_offered()
    {
        // Given
        var root = Root("""{"hosts":{"hermes":{},"hermes_coder":{}}}""");

        // When
        var found = HonchoHosts.Find(root, "mercury", ["default", "mercury", "coder"]);

        // Then
        Assert.Null(found);
    }

    [Fact]
    public void Given_a_rename_and_several_orphans_When_checked_Then_the_old_names_block_is_the_candidate()
    {
        // Given
        var root = Root("""{"hosts":{"hermes_a":{},"hermes_before":{},"hermes_b":{}}}""");

        // When
        var found = HonchoHosts.Find(root, "after", ["default", "after"], renamedFrom: "before");

        // Then
        Assert.Equal(("hermes_before", "hermes_after"), found);
    }

    [Fact]
    public void Given_a_rename_whose_new_key_exists_When_checked_Then_nothing_is_offered()
    {
        // Given
        var root = Root("""{"hosts":{"hermes_before":{},"hermes_after":{}}}""");

        // When
        var found = HonchoHosts.Find(root, "after", ["default", "after"], renamedFrom: "before");

        // Then
        Assert.Null(found);
    }

    [Fact]
    public void Given_the_default_profile_When_checked_Then_nothing_is_offered()
    {
        // Given
        var root = Root("""{"hosts":{"hermes_old":{}}}""");

        // When
        var found = HonchoHosts.Find(root, "default", ["default"]);

        // Then
        Assert.Null(found);
    }
}

public class HonchoSettingsTests
{
    private const string Home = "/h";
    private const string Original = """
        {
          "apiKey": "fake-key-\u00e9\"x",
          "baseUrl": "https://example.test",
          "hosts": {
            "hermes": { "peerName": "me", "n": 1.50 },
            "hermes_mercury-win": { "workspace": "w", "aiPeer": "p" },
            "hermes_coder": { "workspace": "c" }
          },
          "tail": [1, 2]
        }
        """;

    private static (MemoryMachineFiles Files, HonchoSettings Settings, AgentHome Mercury, List<AgentHome> All) Machine(string json, bool ownFile = true)
    {
        var files = new MemoryMachineFiles(Home);
        var mercury = new AgentHome("mercury", Home + "/profiles/mercury");
        files.Put(ownFile ? mercury.Home + "/honcho.json" : Home + "/honcho.json", json);
        List<AgentHome> all = [new("default", Home), mercury, new("coder", Home + "/profiles/coder")];
        return (files, new HonchoSettings(files), mercury, all);
    }

    [Fact]
    public async Task Given_a_renamed_profile_When_checked_Then_the_orphan_block_is_found_with_its_file()
    {
        // Given
        var (_, settings, mercury, all) = Machine(Original);

        // When
        var found = await settings.CheckAsync(mercury, all);

        // Then
        Assert.NotNull(found);
        Assert.Equal("hermes_mercury-win", found.OldKey);
        Assert.Equal("hermes_mercury", found.NewKey);
        Assert.Equal(Home + "/profiles/mercury/honcho.json", found.Path);
    }

    [Fact]
    public async Task Given_a_profile_without_its_own_file_When_checked_Then_the_default_homes_file_is_used()
    {
        // Given
        var (files, settings, mercury, all) = Machine(Original, ownFile: false);

        // When
        var found = await settings.CheckAsync(mercury, all);

        // Then
        Assert.Equal(Home + "/honcho.json", found?.Path);
        Assert.Null(files.Read(mercury.Home + "/honcho.json"));
    }

    [Fact]
    public async Task Given_no_file_at_all_When_checked_Then_nothing_is_offered()
    {
        // Given
        var files = new MemoryMachineFiles(Home);
        var mercury = new AgentHome("mercury", Home + "/profiles/mercury");

        // When
        var found = await new HonchoSettings(files).CheckAsync(mercury, [new("default", Home), mercury]);

        // Then
        Assert.Null(found);
    }

    [Fact]
    public async Task Given_a_mismatch_When_fixed_Then_only_that_key_is_renamed_in_place()
    {
        // Given
        var (files, settings, mercury, all) = Machine(Original);
        var found = (await settings.CheckAsync(mercury, all))!;

        // When
        var outcome = await settings.FixAsync(found);

        // Then
        Assert.Equal(HonchoFixResult.Fixed, outcome.Result);
        var before = JsonNode.Parse(Original)!.AsObject();
        var after = JsonNode.Parse(files.Read(found.Path)!)!.AsObject();
        Assert.Equal(before.Select(p => p.Key), after.Select(p => p.Key));
        Assert.Equal(["hermes", "hermes_mercury", "hermes_coder"], after["hosts"]!.AsObject().Select(p => p.Key));
        Assert.Equal(before["apiKey"]!.ToJsonString(), after["apiKey"]!.ToJsonString());
        Assert.Equal(before["hosts"]!["hermes"]!.ToJsonString(), after["hosts"]!["hermes"]!.ToJsonString());
        Assert.Equal(before["hosts"]!["hermes_mercury-win"]!.ToJsonString(), after["hosts"]!["hermes_mercury"]!.ToJsonString());
        Assert.Equal(before["hosts"]!["hermes_coder"]!.ToJsonString(), after["hosts"]!["hermes_coder"]!.ToJsonString());
        Assert.Equal(before["tail"]!.ToJsonString(), after["tail"]!.ToJsonString());
        Assert.Equal(before["baseUrl"]!.ToJsonString(), after["baseUrl"]!.ToJsonString());
    }

    [Fact]
    public async Task Given_the_file_changed_since_the_check_When_fixed_Then_nothing_is_written()
    {
        // Given
        var (files, settings, mercury, all) = Machine(Original);
        var found = (await settings.CheckAsync(mercury, all))!;
        files.Put(found.Path, Original.Replace("\"w\"", "\"other\""));

        // When
        var outcome = await settings.FixAsync(found);

        // Then
        Assert.Equal(HonchoFixResult.Changed, outcome.Result);
        Assert.Empty(files.Writes);
    }

    [Fact]
    public async Task Given_the_new_key_appeared_since_the_check_When_fixed_Then_nothing_is_written()
    {
        // Given
        var (files, settings, mercury, all) = Machine(Original);
        var found = (await settings.CheckAsync(mercury, all))!;
        var changed = Original.Replace("\"hermes_coder\"", "\"hermes_mercury\"");
        files.Put(found.Path, changed);

        // When
        var outcome = await settings.FixAsync(found with { Hash = HonchoHosts.HashOf(changed) });

        // Then
        Assert.Equal(HonchoFixResult.Changed, outcome.Result);
        Assert.Empty(files.Writes);
    }

    [Fact]
    public async Task Given_hermes_refuses_the_write_When_fixed_Then_it_says_so_plainly()
    {
        // Given
        var (files, settings, mercury, all) = Machine(Original);
        var found = (await settings.CheckAsync(mercury, all))!;
        files.Fail = (op, _) => op == "write" ? "403" : null;

        // When
        var outcome = await settings.FixAsync(found);

        // Then
        Assert.Equal(HonchoFixResult.Refused, outcome.Result);
        Assert.Equal("Hermes refused to change honcho.json.", outcome.Message);
    }

    [Fact]
    public async Task Given_a_rename_with_other_orphans_When_checked_for_the_new_name_Then_the_old_names_block_is_offered()
    {
        // Given
        var json = """{"hosts":{"hermes_stray":{},"hermes_before":{"workspace":"w"}}}""";
        var (_, settings, mercury, all) = Machine(json);
        var renamed = new AgentHome("after", mercury.Home);
        List<AgentHome> now = [all[0], renamed, all[2]];

        // When
        var plain = await settings.CheckAsync(renamed, now);
        var found = await settings.CheckAsync(renamed, now, renamedFrom: "before");

        // Then
        Assert.Null(plain);
        Assert.Equal(("hermes_before", "hermes_after"), (found?.OldKey, found?.NewKey));
    }

    [Fact]
    public void Given_a_memory_mismatch_When_noticed_Then_the_wording_is_plain_and_dismissible()
    {
        // Given
        var memory = new HonchoMismatch("mercury", "hermes_mercury-win", "hermes_mercury", "/p", "h");
        var problem = new AgentProblem("mercury", null, null, memory);

        // When
        var notice = problem.Notice("local", "Mercury", "Home", DateTimeOffset.UtcNow);
        var dismissed = problem.Without(new HashSet<string>(notice.DismissKeys), "local");

        // Then
        Assert.Equal("Memory settings are under an old name", notice.Title);
        Assert.Equal("Honcho memory is paused for Mercury because its settings are saved under \"hermes_mercury-win\" from before a rename. Fix moves them to \"hermes_mercury\"; nothing else changes.", notice.Items.Single().Text);
        Assert.Null(dismissed);
    }
}
