using Mercury.Core.Groups;

namespace Mercury.Tests;

public class RulesPushPluginTests
{
    private sealed class FakeSouls : ISoulStore
    {
        public Dictionary<(string, string), string> Souls { get; } = [];
        public List<(string Host, string Profile, string Text)> Saved { get; } = [];
        public HashSet<string> FailSave { get; } = [];

        public Task<string> ReadAsync(string hostId, string profile, CancellationToken ct) => Task.FromResult(Souls.GetValueOrDefault((hostId, profile), ""));

        public Task WriteAsync(string hostId, string profile, string text, CancellationToken ct)
        {
            if (FailSave.Contains(profile)) throw new InvalidOperationException("save refused");
            Saved.Add((hostId, profile, text));
            Souls[(hostId, profile)] = text;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeFiles : IRulesFiles
    {
        public HashSet<string> Plugin { get; } = [];
        public Dictionary<string, string> Files { get; } = [];
        public List<string> Log { get; } = [];
        public HashSet<string> FailWrite { get; } = [];
        public HashSet<string> FailProbe { get; } = [];

        public Task<bool> ServedByPluginAsync(SoulTarget t, CancellationToken ct) =>
            FailProbe.Contains(t.Profile) ? throw new InvalidOperationException("no answer") : Task.FromResult(Plugin.Contains(t.Profile));

        public Task<string?> ReadAsync(SoulTarget t, CancellationToken ct) => Task.FromResult(Files.GetValueOrDefault(t.Profile));

        public Task WriteAsync(SoulTarget t, string rules, CancellationToken ct)
        {
            if (FailWrite.Contains(t.Profile)) throw new InvalidOperationException("write refused");
            Log.Add("write " + t.Profile);
            Files[t.Profile] = rules;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(SoulTarget t, CancellationToken ct)
        {
            Log.Add("delete " + t.Profile);
            Files.Remove(t.Profile);
            return Task.CompletedTask;
        }
    }

    private static SoulTarget T(string profile, bool online = true) => new(profile, profile.ToUpperInvariant(), profile, "h1", "H1", online);

    private const string Rules = "Be kind.";

    private static string Soul(string rules = Rules) => "I am X.\n\n" + GroupMembership.Block("studio", rules) + "\n";

    [Fact]
    public async Task Given_a_plugin_member_whose_soul_still_carries_the_block_When_checked_Then_it_is_to_be_moved()
    {
        // Given
        var (souls, files) = (new FakeSouls(), new FakeFiles());
        souls.Souls[("h1", "a")] = Soul();
        files.Plugin.Add("a");
        // When
        var checks = await RulesPush.CheckAsync([T("a")], souls, "studio", _ => Rules, files);
        // Then
        Assert.Equal(SoulBlockState.MoveToPlugin, Assert.Single(checks).State);
        Assert.Single(RulesPush.WillChange(checks));
    }

    [Fact]
    public async Task Given_a_plugin_member_with_a_current_rules_file_and_no_block_When_checked_Then_it_is_served_by_the_plugin()
    {
        // Given
        var (souls, files) = (new FakeSouls(), new FakeFiles());
        souls.Souls[("h1", "a")] = "I am X.\n";
        files.Plugin.Add("a");
        files.Files["a"] = Rules + "\n";
        // When
        var checks = await RulesPush.CheckAsync([T("a")], souls, "studio", _ => Rules, files);
        // Then
        Assert.Equal(SoulBlockState.Plugin, Assert.Single(checks).State);
        Assert.Empty(RulesPush.WillChange(checks));
    }

    [Fact]
    public async Task Given_a_plugin_member_with_an_outdated_rules_file_When_checked_Then_its_file_is_pending()
    {
        // Given
        var (souls, files) = (new FakeSouls(), new FakeFiles());
        files.Plugin.Add("a");
        files.Files["a"] = "Old.";
        // When
        var checks = await RulesPush.CheckAsync([T("a")], souls, "studio", _ => Rules, files);
        // Then
        Assert.Equal(SoulBlockState.PluginPending, Assert.Single(checks).State);
        Assert.Single(RulesPush.WillChange(checks));
    }

    [Fact]
    public async Task Given_a_member_without_the_plugin_When_checked_Then_it_stays_on_the_soul_path()
    {
        // Given
        var (souls, files) = (new FakeSouls(), new FakeFiles());
        souls.Souls[("h1", "a")] = Soul("Old.");
        // When
        var checks = await RulesPush.CheckAsync([T("a")], souls, "studio", _ => Rules, files);
        // Then
        Assert.Equal(SoulBlockState.Outdated, Assert.Single(checks).State);
    }

    [Fact]
    public async Task Given_the_plugin_probe_fails_When_checked_Then_the_member_is_unknown_and_nothing_will_change()
    {
        // Given
        var (souls, files) = (new FakeSouls(), new FakeFiles());
        files.FailProbe.Add("a");
        // When
        var checks = await RulesPush.CheckAsync([T("a")], souls, "studio", _ => Rules, files);
        // Then
        Assert.Equal(SoulBlockState.Unknown, Assert.Single(checks).State);
        Assert.Contains("no answer", checks[0].Note);
        Assert.Empty(RulesPush.WillChange(checks));
    }

    [Fact]
    public async Task Given_a_member_to_move_When_applied_Then_the_rules_file_is_written_before_the_block_is_removed()
    {
        // Given
        var (souls, files) = (new FakeSouls(), new FakeFiles());
        souls.Souls[("h1", "a")] = Soul();
        files.Plugin.Add("a");
        var checks = await RulesPush.CheckAsync([T("a")], souls, "studio", _ => Rules, files);
        // When
        var results = await RulesPush.ApplyAsync(checks, souls, "studio", _ => Rules, files);
        // Then
        Assert.Equal(PushOutcome.Moved, Assert.Single(results).Outcome);
        Assert.Equal(Rules, files.Files["a"]);
        Assert.Equal("I am X.\n", souls.Souls[("h1", "a")]);
        Assert.False(GroupMembership.HasBlock(souls.Souls[("h1", "a")], "studio"));
        Assert.Equal(["write a"], files.Log);
    }

    [Fact]
    public async Task Given_removing_the_block_fails_When_applied_Then_the_rules_file_is_deleted_again_so_rules_are_never_doubled()
    {
        // Given
        var (souls, files) = (new FakeSouls(), new FakeFiles());
        souls.Souls[("h1", "a")] = Soul();
        souls.FailSave.Add("a");
        files.Plugin.Add("a");
        var checks = await RulesPush.CheckAsync([T("a")], souls, "studio", _ => Rules, files);
        // When
        var results = await RulesPush.ApplyAsync(checks, souls, "studio", _ => Rules, files);
        // Then
        Assert.Equal(PushOutcome.Failed, Assert.Single(results).Outcome);
        Assert.Contains("save refused", results[0].Note);
        Assert.False(files.Files.ContainsKey("a"));
        Assert.True(GroupMembership.HasBlock(souls.Souls[("h1", "a")], "studio"));
    }

    [Fact]
    public async Task Given_writing_the_rules_file_fails_When_applied_Then_the_soul_keeps_its_block()
    {
        // Given
        var (souls, files) = (new FakeSouls(), new FakeFiles());
        souls.Souls[("h1", "a")] = Soul();
        files.Plugin.Add("a");
        files.FailWrite.Add("a");
        var checks = await RulesPush.CheckAsync([T("a")], souls, "studio", _ => Rules, files);
        // When
        var results = await RulesPush.ApplyAsync(checks, souls, "studio", _ => Rules, files);
        // Then
        Assert.Equal(PushOutcome.Failed, Assert.Single(results).Outcome);
        Assert.Empty(souls.Saved);
    }

    [Fact]
    public async Task Given_a_pending_rules_file_When_applied_Then_only_the_file_is_written_and_the_soul_is_untouched()
    {
        // Given
        var (souls, files) = (new FakeSouls(), new FakeFiles());
        souls.Souls[("h1", "a")] = "I am X.\n";
        files.Plugin.Add("a");
        files.Files["a"] = "Old.";
        var checks = await RulesPush.CheckAsync([T("a")], souls, "studio", _ => Rules, files);
        // When
        var results = await RulesPush.ApplyAsync(checks, souls, "studio", _ => Rules, files);
        // Then
        Assert.Equal(PushOutcome.Updated, Assert.Single(results).Outcome);
        Assert.Equal(Rules, files.Files["a"]);
        Assert.Empty(souls.Saved);
    }

    [Fact]
    public async Task Given_a_plugin_member_and_a_soul_member_When_applied_Then_each_gets_only_its_own_path()
    {
        // Given
        var (souls, files) = (new FakeSouls(), new FakeFiles());
        souls.Souls[("h1", "a")] = Soul();
        souls.Souls[("h1", "b")] = Soul("Old.");
        files.Plugin.Add("a");
        var checks = await RulesPush.CheckAsync([T("a"), T("b")], souls, "studio", _ => Rules, files);
        // When
        var results = await RulesPush.ApplyAsync(checks, souls, "studio", _ => Rules, files);
        // Then
        Assert.Equal([PushOutcome.Moved, PushOutcome.Updated], results.Select(r => r.Outcome));
        Assert.False(files.Files.ContainsKey("b"));
        Assert.Equal(SoulBlockState.Current, SoulBlocks.State(souls.Souls[("h1", "b")], "studio", Rules));
        Assert.False(GroupMembership.HasBlock(souls.Souls[("h1", "a")], "studio"));
    }

    [Fact]
    public async Task Given_a_plugin_member_already_served_When_applied_Then_nothing_is_written()
    {
        // Given
        var (souls, files) = (new FakeSouls(), new FakeFiles());
        files.Plugin.Add("a");
        files.Files["a"] = Rules;
        var checks = await RulesPush.CheckAsync([T("a")], souls, "studio", _ => Rules, files);
        // When
        var results = await RulesPush.ApplyAsync(checks, souls, "studio", _ => Rules, files);
        // Then
        Assert.Equal(PushOutcome.AlreadyCurrent, Assert.Single(results).Outcome);
        Assert.Empty(files.Log);
        Assert.Empty(souls.Saved);
    }

    [Fact]
    public void Given_a_soul_with_two_groups_When_one_block_is_removed_Then_the_other_and_the_agents_text_stay()
    {
        // Given
        var soul = "I am X.\n\n" + GroupMembership.Block("studio", Rules) + "\n\n" + GroupMembership.Block("lab", "Lab rules.") + "\n";
        // When
        var next = SoulBlocks.Remove(soul, "studio");
        // Then
        Assert.Equal("I am X.\n\n" + GroupMembership.Block("lab", "Lab rules.") + "\n", next);
    }

    [Fact]
    public void Given_a_soul_without_the_block_When_it_is_removed_Then_the_text_is_unchanged()
    {
        // Given / When / Then
        Assert.Equal("I am X.\n", SoulBlocks.Remove("I am X.\n", "studio"));
    }

    [Fact]
    public void Given_a_block_without_its_closing_marker_When_removed_Then_it_is_refused()
    {
        // Given / When / Then
        Assert.Throws<InvalidOperationException>(() => SoulBlocks.Remove("I am X.\n<!-- collab-group:studio -->\nBe kind.", "studio"));
    }

    [Fact]
    public void Given_a_soul_that_is_only_the_block_When_removed_Then_it_becomes_empty()
    {
        // Given / When / Then
        Assert.Equal("", SoulBlocks.Remove(GroupMembership.Block("studio", Rules) + "\n", "studio"));
    }
}
