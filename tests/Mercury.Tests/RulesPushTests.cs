using Mercury.Core.Groups;

namespace Mercury.Tests;

public class RulesPushTests
{
    private sealed class FakeSouls : ISoulStore
    {
        public Dictionary<(string, string), string> Souls { get; } = [];
        public List<(string Host, string Profile, string Text)> Saved { get; } = [];
        public HashSet<string> FailRead { get; } = [];
        public HashSet<string> FailSave { get; } = [];

        public Task<string> ReadAsync(string hostId, string profile, CancellationToken ct)
        {
            if (FailRead.Contains(profile)) throw new InvalidOperationException("read refused");
            return Task.FromResult(Souls.GetValueOrDefault((hostId, profile), ""));
        }

        public Task WriteAsync(string hostId, string profile, string text, CancellationToken ct)
        {
            if (FailSave.Contains(profile)) throw new InvalidOperationException("save refused");
            Saved.Add((hostId, profile, text));
            Souls[(hostId, profile)] = text;
            return Task.CompletedTask;
        }
    }

    private static SoulTarget T(string profile, string host = "h1", bool online = true) => new(profile, profile.ToUpperInvariant(), profile, host, host.ToUpperInvariant(), online);

    private const string Rules = "Be kind.";

    [Fact]
    public void Given_a_soul_with_the_current_rules_in_its_block_When_checked_Then_it_is_current()
    {
        Assert.Equal(SoulBlockState.Current, SoulBlocks.State("I am X.\n\n" + GroupMembership.Block("studio", Rules) + "\n", "studio", Rules));
    }

    [Fact]
    public void Given_a_block_with_other_text_When_checked_Then_it_is_outdated()
    {
        Assert.Equal(SoulBlockState.Outdated, SoulBlocks.State(GroupMembership.Block("studio", "Old rules."), "studio", Rules));
    }

    [Fact]
    public void Given_a_soul_without_the_marker_When_checked_Then_it_is_missing()
    {
        Assert.Equal(SoulBlockState.Missing, SoulBlocks.State("I am X.", "studio", Rules));
    }

    [Fact]
    public void Given_a_block_that_differs_only_in_line_endings_and_edge_blanks_When_checked_Then_it_is_current()
    {
        Assert.Equal(SoulBlockState.Current, SoulBlocks.State("<!-- collab-group:studio -->\r\n\r\nBe kind.\r\n\r\n<!-- /collab-group:studio -->", "studio", Rules));
    }

    [Fact]
    public void Given_two_groups_blocks_When_one_is_checked_Then_the_other_is_ignored()
    {
        // Given
        var soul = GroupMembership.Block("other", "Other rules.") + "\n\n" + GroupMembership.Block("studio", Rules);

        // When / Then
        Assert.Equal(SoulBlockState.Current, SoulBlocks.State(soul, "studio", Rules));
    }

    [Fact]
    public void Given_an_outdated_block_When_replaced_Then_only_the_text_between_the_markers_changes()
    {
        // Given
        var soul = "I am X.\n\n" + GroupMembership.Block("studio", "Old.") + "\n\nMy notes.\n";

        // When
        var next = SoulBlocks.Replace(soul, "studio", Rules);

        // Then
        Assert.Equal("I am X.\n\n" + GroupMembership.Block("studio", Rules) + "\n\nMy notes.\n", next);
    }

    [Fact]
    public void Given_a_missing_block_When_replaced_Then_it_is_appended_at_the_end()
    {
        Assert.Equal("I am X.\n\n" + GroupMembership.Block("studio", Rules) + "\n", SoulBlocks.Replace("I am X.\n", "studio", Rules));
    }

    [Fact]
    public void Given_an_opening_marker_with_no_closing_one_When_replaced_Then_it_is_refused()
    {
        Assert.Throws<InvalidOperationException>(() => SoulBlocks.Replace("x\n<!-- collab-group:studio -->\nold", "studio", Rules));
    }

    [Fact]
    public async Task Given_members_in_three_states_When_checked_Then_each_state_is_reported_with_no_writes()
    {
        // Given
        var souls = new FakeSouls();
        souls.Souls[("h1", "cur")] = GroupMembership.Block("studio", Rules);
        souls.Souls[("h1", "old")] = GroupMembership.Block("studio", "Old.");
        souls.Souls[("h1", "none")] = "I am X.";

        // When
        var checks = await RulesPush.CheckAsync([T("cur"), T("old"), T("none")], souls, "studio", Rules);

        // Then
        Assert.Equal([SoulBlockState.Current, SoulBlockState.Outdated, SoulBlockState.Missing], checks.Select(c => c.State));
        Assert.Empty(souls.Saved);
    }

    [Fact]
    public async Task Given_an_offline_member_When_checked_Then_it_is_unknown_and_not_read()
    {
        // Given
        var souls = new FakeSouls { FailRead = { "off" } };

        // When
        var checks = await RulesPush.CheckAsync([T("off", online: false)], souls, "studio", Rules);

        // Then
        Assert.Equal(SoulBlockState.Unknown, checks[0].State);
        Assert.Contains("offline", checks[0].Note);
    }

    [Fact]
    public async Task Given_a_read_that_fails_When_checked_Then_that_member_is_unknown_with_the_reason_and_the_rest_are_read()
    {
        // Given
        var souls = new FakeSouls { FailRead = { "bad" } };
        souls.Souls[("h1", "ok")] = "x";

        // When
        var checks = await RulesPush.CheckAsync([T("bad"), T("ok")], souls, "studio", Rules);

        // Then
        Assert.Equal(SoulBlockState.Unknown, checks[0].State);
        Assert.Contains("read refused", checks[0].Note);
        Assert.Equal(SoulBlockState.Missing, checks[1].State);
    }

    [Fact]
    public async Task Given_outdated_missing_current_and_offline_members_When_pushed_Then_only_the_first_two_are_written_and_each_has_its_result()
    {
        // Given
        var souls = new FakeSouls();
        souls.Souls[("h1", "cur")] = GroupMembership.Block("studio", Rules);
        souls.Souls[("h1", "old")] = "I am old.\n\n" + GroupMembership.Block("studio", "Old.") + "\n";
        souls.Souls[("h1", "none")] = "I am none.";
        var checks = await RulesPush.CheckAsync([T("cur"), T("old"), T("none"), T("off", online: false)], souls, "studio", Rules);

        // When
        var results = await RulesPush.ApplyAsync(checks, souls, "studio", Rules);

        // Then
        Assert.Equal([PushOutcome.AlreadyCurrent, PushOutcome.Updated, PushOutcome.Added, PushOutcome.SkippedOffline], results.Select(r => r.Outcome));
        Assert.Equal(["old", "none"], souls.Saved.Select(s => s.Profile));
        Assert.Equal("I am old.\n\n" + GroupMembership.Block("studio", Rules) + "\n", souls.Saved[0].Text);
        Assert.Contains("OFF", results[3].Note);
    }

    [Fact]
    public async Task Given_a_soul_that_changed_after_the_check_When_pushed_Then_the_fresh_text_is_what_is_edited()
    {
        // Given
        var souls = new FakeSouls();
        souls.Souls[("h1", "a")] = "v1";
        var checks = await RulesPush.CheckAsync([T("a")], souls, "studio", Rules);
        souls.Souls[("h1", "a")] = "v2 edited meanwhile";

        // When
        await RulesPush.ApplyAsync(checks, souls, "studio", Rules);

        // Then
        Assert.StartsWith("v2 edited meanwhile\n\n<!-- collab-group:studio -->", souls.Saved[0].Text);
    }

    [Fact]
    public async Task Given_one_save_that_fails_When_pushed_Then_it_is_reported_and_the_next_member_is_still_written()
    {
        // Given
        var souls = new FakeSouls { FailSave = { "a" } };
        var checks = await RulesPush.CheckAsync([T("a"), T("b")], souls, "studio", Rules);

        // When
        var results = await RulesPush.ApplyAsync(checks, souls, "studio", Rules);

        // Then
        Assert.Equal([PushOutcome.Failed, PushOutcome.Added], results.Select(r => r.Outcome));
        Assert.Contains("save refused", results[0].Note);
        Assert.Equal(["b"], souls.Saved.Select(s => s.Profile));
    }

    [Fact]
    public async Task Given_a_broken_block_When_pushed_Then_that_member_fails_with_a_reason_and_is_not_written()
    {
        // Given
        var souls = new FakeSouls();
        souls.Souls[("h1", "a")] = "<!-- collab-group:studio -->\nno end";
        var checks = await RulesPush.CheckAsync([T("a")], souls, "studio", Rules);

        // When
        var results = await RulesPush.ApplyAsync(checks, souls, "studio", Rules);

        // Then
        Assert.Equal(PushOutcome.Failed, results[0].Outcome);
        Assert.Contains("closing marker", results[0].Note);
        Assert.Empty(souls.Saved);
    }

    [Fact]
    public async Task Given_an_unknown_state_from_a_failed_read_When_pushed_Then_it_is_failed_and_not_written()
    {
        // Given
        var souls = new FakeSouls { FailRead = { "a" } };
        var checks = await RulesPush.CheckAsync([T("a")], souls, "studio", Rules);

        // When
        var results = await RulesPush.ApplyAsync(checks, souls, "studio", Rules);

        // Then
        Assert.Equal(PushOutcome.Failed, results[0].Outcome);
        Assert.Empty(souls.Saved);
    }

    [Fact]
    public void Given_changes_When_the_confirm_lines_are_listed_Then_only_agents_that_change_appear_grouped_by_machine()
    {
        // Given
        var checks = new[]
        {
            new SoulCheck(T("cur"), SoulBlockState.Current, null),
            new SoulCheck(T("old", "h2"), SoulBlockState.Outdated, null),
            new SoulCheck(T("none"), SoulBlockState.Missing, null),
            new SoulCheck(T("off", online: false), SoulBlockState.Unknown, "offline"),
        };

        // When
        var plan = RulesPush.WillChange(checks);

        // Then
        Assert.Equal(["none", "old"], plan.Select(c => c.Target.Profile));
    }
}
