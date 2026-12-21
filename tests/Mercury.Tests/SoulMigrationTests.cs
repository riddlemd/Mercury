using Mercury.Core.Groups;

namespace Mercury.Tests;

public class SoulMigrationTests
{
    private sealed class FakeSouls : ISoulStore
    {
        public Dictionary<(string, string), string> Souls { get; } = [];
        public List<string> Log { get; } = [];
        public HashSet<string> FailRead { get; } = [];
        public HashSet<string> FailSave { get; } = [];

        public Task<string> ReadAsync(string hostId, string profile, CancellationToken ct) =>
            FailRead.Contains(profile) ? throw new InvalidOperationException("read refused") : Task.FromResult(Souls.GetValueOrDefault((hostId, profile), ""));

        public Task WriteAsync(string hostId, string profile, string text, CancellationToken ct)
        {
            if (FailSave.Contains(profile)) throw new InvalidOperationException("save refused");
            Log.Add("soul " + profile);
            Souls[(hostId, profile)] = text;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeFiles(List<string> log) : IRulesFiles
    {
        public Dictionary<string, string> Files { get; } = [];
        public HashSet<string> FailWrite { get; } = [];

        public Task WriteAsync(SoulTarget t, string rules, CancellationToken ct)
        {
            if (FailWrite.Contains(t.Profile)) throw new InvalidOperationException("write refused");
            log.Add("file " + t.Profile);
            Files[t.Profile] = rules;
            return Task.CompletedTask;
        }
    }

    private static SoulTarget T(string profile, bool online = true) => new(profile, profile.ToUpperInvariant(), profile, "h1", "H1", online);

    private static string Block(string key, string rules) => $"{GroupMembership.OpenMarker(key)}\n{rules}\n{GroupMembership.CloseMarker(key)}";

    private static string Soul(string rules = "Be kind.") => "I am X.\n\n" + Block("studio", rules) + "\n";

    private static (FakeSouls Souls, FakeFiles Files) World()
    {
        var souls = new FakeSouls();
        return (souls, new FakeFiles(souls.Log));
    }

    [Fact]
    public async Task Given_members_with_and_without_the_block_When_scanned_Then_only_those_carrying_it_are_listed()
    {
        // Given
        var (souls, _) = World();
        souls.Souls[("h1", "a")] = Soul();
        souls.Souls[("h1", "b")] = "I am B.\n";
        souls.Souls[("h1", "c")] = Block("lab", "Lab.");
        // When
        var found = await SoulMigration.FindAsync([T("a"), T("b"), T("c")], souls, "studio");
        // Then
        Assert.Equal(["a"], found.Select(t => t.Profile));
    }

    [Fact]
    public async Task Given_an_offline_member_or_an_unreadable_soul_When_scanned_Then_it_is_not_listed_and_nothing_is_written()
    {
        // Given
        var (souls, _) = World();
        souls.Souls[("h1", "a")] = Soul();
        souls.Souls[("h1", "b")] = Soul();
        souls.FailRead.Add("b");
        // When
        var found = await SoulMigration.FindAsync([T("a", online: false), T("b")], souls, "studio");
        // Then
        Assert.Empty(found);
        Assert.Empty(souls.Log);
    }

    [Fact]
    public async Task Given_a_member_to_move_When_moved_Then_its_rules_file_is_written_before_the_block_is_removed()
    {
        // Given
        var (souls, files) = World();
        souls.Souls[("h1", "a")] = Soul();
        // When
        var results = await SoulMigration.MoveAsync([T("a")], souls, "studio", _ => "New rules.", files);
        // Then
        Assert.Equal(MoveOutcome.Moved, Assert.Single(results).Outcome);
        Assert.Equal(["file a", "soul a"], souls.Log);
        Assert.Equal("New rules.", files.Files["a"]);
        Assert.Equal("I am X.\n", souls.Souls[("h1", "a")]);
    }

    [Fact]
    public async Task Given_the_rules_file_cannot_be_written_When_moved_Then_the_soul_keeps_its_block()
    {
        // Given
        var (souls, files) = World();
        souls.Souls[("h1", "a")] = Soul();
        files.FailWrite.Add("a");
        // When
        var results = await SoulMigration.MoveAsync([T("a")], souls, "studio", _ => "R", files);
        // Then
        var r = Assert.Single(results);
        Assert.Equal(MoveOutcome.Failed, r.Outcome);
        Assert.Contains("write refused", r.Note);
        Assert.Equal(Soul(), souls.Souls[("h1", "a")]);
        Assert.Empty(souls.Log);
    }

    [Fact]
    public async Task Given_the_block_cannot_be_removed_When_moved_Then_it_fails_and_the_rules_file_stays_for_the_plugins_guard()
    {
        // Given
        var (souls, files) = World();
        souls.Souls[("h1", "a")] = Soul();
        souls.FailSave.Add("a");
        // When
        var results = await SoulMigration.MoveAsync([T("a")], souls, "studio", _ => "R", files);
        // Then
        var r = Assert.Single(results);
        Assert.Equal(MoveOutcome.Failed, r.Outcome);
        Assert.Contains("save refused", r.Note);
        Assert.True(files.Files.ContainsKey("a"));
    }

    [Fact]
    public async Task Given_a_block_without_its_closing_marker_When_moved_Then_that_member_fails_and_the_next_one_is_moved()
    {
        // Given
        var (souls, files) = World();
        souls.Souls[("h1", "a")] = "I am A.\n" + GroupMembership.OpenMarker("studio") + "\nBe kind.";
        souls.Souls[("h1", "b")] = Soul();
        // When
        var results = await SoulMigration.MoveAsync([T("a"), T("b")], souls, "studio", _ => "R", files);
        // Then
        Assert.Equal([MoveOutcome.Failed, MoveOutcome.Moved], results.Select(r => r.Outcome));
        Assert.Contains("closing marker", results[0].Note);
    }

    [Fact]
    public async Task Given_an_offline_member_When_moved_Then_it_is_skipped_and_named()
    {
        // Given
        var (souls, files) = World();
        // When
        var results = await SoulMigration.MoveAsync([T("a", online: false)], souls, "studio", _ => "R", files);
        // Then
        var r = Assert.Single(results);
        Assert.Equal(MoveOutcome.Skipped, r.Outcome);
        Assert.Contains("offline", r.Note);
        Assert.Empty(files.Files);
    }

    [Fact]
    public async Task Given_the_block_is_already_gone_When_moved_Then_only_the_rules_file_is_written()
    {
        // Given
        var (souls, files) = World();
        souls.Souls[("h1", "a")] = "I am X.\n";
        // When
        var results = await SoulMigration.MoveAsync([T("a")], souls, "studio", _ => "R", files);
        // Then
        Assert.Equal(MoveOutcome.Moved, Assert.Single(results).Outcome);
        Assert.Equal(["file a"], souls.Log);
    }

    [Fact]
    public async Task Given_progress_When_moved_Then_each_result_is_reported_as_it_lands()
    {
        // Given
        var (souls, files) = World();
        souls.Souls[("h1", "a")] = Soul();
        var seen = new List<string>();
        // When
        await SoulMigration.MoveAsync([T("a"), T("b", online: false)], souls, "studio", _ => "R", files, r => seen.Add(r.Target.Profile));
        // Then
        Assert.Equal(["a", "b"], seen);
    }

    [Fact]
    public void Given_a_soul_with_two_groups_When_one_block_is_removed_Then_the_other_and_the_agents_text_stay()
    {
        // Given
        var soul = "I am X.\n\n" + Block("studio", "Be kind.") + "\n\n" + Block("lab", "Lab rules.") + "\n";
        // When
        var next = SoulBlocks.Remove(soul, "studio");
        // Then
        Assert.Equal("I am X.\n\n" + Block("lab", "Lab rules.") + "\n", next);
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
        Assert.Equal("", SoulBlocks.Remove(Block("studio", "Be kind.") + "\n", "studio"));
    }
}
