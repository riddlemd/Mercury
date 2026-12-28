using Mercury.Core.Groups.Store;

namespace Mercury.Tests;

public class RulesFilesKeeperTests
{
    private const string Id = "studio-1a2b3c";

    private static StoreMachine M(string id, MemoryMachineFiles files, bool online = true) => new(id, id.ToUpperInvariant(), id, false, online, files);

    private static MemberRulesItem Item(string profile, string rules, bool ready = true) => new("m1", profile, rules, "{}\n", ready);

    private static Task Run(RulesFilesKeeper keeper, IReadOnlyList<MemberRulesItem> items, StoreMachine machine,
        Func<IReadOnlyList<RulesFileResult>, Task>? after = null) =>
        keeper.RunAsync("studio", Id, items, [machine], ["m1"], after);

    [Fact]
    public async Task Given_a_slow_pass_When_three_triggers_arrive_with_the_same_text_Then_the_file_is_written_once()
    {
        // Given
        var files = new MemoryMachineFiles("/h") { Delay = TimeSpan.FromMilliseconds(20) };
        var keeper = new RulesFilesKeeper();
        var machine = M("m1", files);
        // When
        var runs = Enumerable.Range(0, 3).Select(_ => Run(keeper, [Item("scribe", "Rules.")], machine)).ToArray();
        await Task.WhenAll(runs);
        // Then: one rules file and one details file
        Assert.Equal(2, files.Writes.Count);
        Assert.Equal("Rules.", files.Read(MemberRulesFiles.Rules("/h", Id, "scribe")));
    }

    [Fact]
    public async Task Given_a_pass_in_flight_When_the_text_changes_Then_the_last_text_lands_last()
    {
        // Given
        var files = new MemoryMachineFiles("/h") { Delay = TimeSpan.FromMilliseconds(20) };
        var keeper = new RulesFilesKeeper();
        var machine = M("m1", files);
        // When
        var first = Run(keeper, [Item("scribe", "Old.")], machine);
        await Task.Delay(30);
        var second = Run(keeper, [Item("scribe", "New.")], machine);
        await Task.WhenAll(first, second);
        // Then
        Assert.Equal("New.", files.Read(MemberRulesFiles.Rules("/h", Id, "scribe")));
        Assert.Equal(MemberRulesFiles.Rules("/h", Id, "scribe"), files.Writes[^1]);
    }

    [Fact]
    public async Task Given_a_written_member_When_its_machine_flaps_offline_and_online_with_the_same_text_Then_nothing_is_written_again()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        var keeper = new RulesFilesKeeper();
        var item = Item("scribe", "Rules.");
        await Run(keeper, [item], M("m1", files));
        var writes = files.Writes.Count;
        // When
        await Run(keeper, [item], M("m1", files, online: false));
        files.Put(MemberRulesFiles.Rules("/h", Id, "scribe"), "Edited by hand.");
        await Run(keeper, [item], M("m1", files));
        // Then: the keeper trusts what it already confirmed
        Assert.Equal(writes, files.Writes.Count);
    }

    [Fact]
    public async Task Given_a_member_whose_machine_was_offline_When_it_comes_online_Then_its_file_is_written()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        var keeper = new RulesFilesKeeper();
        var item = Item("scribe", "Rules.");
        await Run(keeper, [item], M("m1", files, online: false));
        // When
        await Run(keeper, [item], M("m1", files));
        // Then
        Assert.Equal("Rules.", files.Read(MemberRulesFiles.Rules("/h", Id, "scribe")));
    }

    [Fact]
    public async Task Given_a_member_whose_home_is_not_known_When_the_home_becomes_known_Then_it_is_skipped_then_written_once()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        var keeper = new RulesFilesKeeper();
        var machine = M("m1", files);
        // When
        await Run(keeper, [Item("scribe", "Generic.", ready: false)], machine);
        var skipped = files.Writes.Count;
        await Run(keeper, [Item("scribe", "With path.")], machine);
        await Run(keeper, [Item("scribe", "With path.")], machine);
        // Then
        Assert.Equal(0, skipped);
        Assert.Equal(2, files.Writes.Count);
        Assert.Equal("With path.", files.Read(MemberRulesFiles.Rules("/h", Id, "scribe")));
    }

    [Fact]
    public async Task Given_a_member_not_ready_yet_When_the_pass_prunes_Then_its_existing_file_stays()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        files.Put(MemberRulesFiles.Rules("/h", Id, "scribe"), "Existing.");
        var keeper = new RulesFilesKeeper();
        // When
        await Run(keeper, [Item("scribe", "Generic.", ready: false)], M("m1", files));
        // Then
        Assert.Equal("Existing.", files.Read(MemberRulesFiles.Rules("/h", Id, "scribe")));
    }

    [Fact]
    public async Task Given_a_failed_write_When_the_next_trigger_arrives_Then_the_write_is_tried_again()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        var keeper = new RulesFilesKeeper();
        var machine = M("m1", files);
        files.Fail = (op, _) => op == "write" ? "refused" : null;
        await Run(keeper, [Item("scribe", "Rules.")], machine);
        files.Fail = null;
        // When
        await Run(keeper, [Item("scribe", "Rules.")], machine);
        // Then
        Assert.Equal("Rules.", files.Read(MemberRulesFiles.Rules("/h", Id, "scribe")));
    }

    [Fact]
    public async Task Given_a_gone_member_on_an_offline_machine_When_the_machine_comes_online_Then_its_file_is_removed()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        files.Put(MemberRulesFiles.Rules("/h", Id, "gone"), "Old.");
        var keeper = new RulesFilesKeeper();
        await Run(keeper, [Item("scribe", "Rules.")], M("m1", files, online: false));
        // When
        await Run(keeper, [Item("scribe", "Rules.")], M("m1", files));
        // Then
        Assert.Null(files.Read(MemberRulesFiles.Rules("/h", Id, "gone")));
    }

    [Fact]
    public async Task Given_a_pass_that_did_nothing_When_triggered_again_Then_the_after_step_is_not_run()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        var keeper = new RulesFilesKeeper();
        var machine = M("m1", files);
        var passes = 0;
        Task After(IReadOnlyList<RulesFileResult> _) { passes++; return Task.CompletedTask; }
        await Run(keeper, [Item("scribe", "Rules.")], machine, After);
        // When
        await Run(keeper, [Item("scribe", "Rules.")], machine, After);
        // Then
        Assert.Equal(1, passes);
    }

    [Fact]
    public async Task Given_a_pass_in_flight_When_the_same_text_is_triggered_again_Then_it_waits_and_writes_nothing_more()
    {
        // Given
        var files = new MemoryMachineFiles("/h") { Delay = TimeSpan.FromMilliseconds(30) };
        var keeper = new RulesFilesKeeper();
        var machine = M("m1", files);
        var first = Run(keeper, [Item("scribe", "Rules.")], machine);
        await Task.Delay(45);
        // When
        var second = Run(keeper, [Item("scribe", "Rules.")], machine);
        await Task.WhenAll(first, second);
        // Then
        Assert.Equal(2, files.Writes.Count);
    }

    [Fact]
    public async Task Given_a_pass_in_flight_When_two_newer_texts_follow_Then_the_newest_wins()
    {
        // Given
        var files = new MemoryMachineFiles("/h") { Delay = TimeSpan.FromMilliseconds(30) };
        var keeper = new RulesFilesKeeper();
        var machine = M("m1", files);
        var first = Run(keeper, [Item("scribe", "Old.")], machine);
        await Task.Delay(45);
        // When
        var middle = Run(keeper, [Item("scribe", "Middle.")], machine);
        var last = Run(keeper, [Item("scribe", "New.")], machine);
        await Task.WhenAll(first, middle, last);
        // Then
        Assert.Equal("New.", files.Read(MemberRulesFiles.Rules("/h", Id, "scribe")));
    }

    [Fact]
    public async Task Given_a_file_that_already_holds_the_text_When_it_is_confirmed_Then_a_later_pass_does_not_read_or_write_it()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        var item = Item("scribe", "Rules.");
        await MemberRulesSync.WriteAsync(files, Id, item, CancellationToken.None);
        files.Writes.Clear();
        var keeper = new RulesFilesKeeper();
        await Run(keeper, [item], M("m1", files));
        files.Put(MemberRulesFiles.Rules("/h", Id, "scribe"), "Edited by hand.");
        // When
        await Run(keeper, [item], M("m1", files));
        // Then
        Assert.Empty(files.Writes);
    }

    [Fact]
    public async Task Given_a_prune_that_failed_When_the_next_trigger_arrives_Then_the_stray_file_is_removed()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        files.Put(MemberRulesFiles.Rules("/h", Id, "gone"), "Old.");
        var keeper = new RulesFilesKeeper();
        var machine = M("m1", files);
        files.Fail = (op, _) => op == "list" ? "refused" : null;
        await Run(keeper, [Item("scribe", "Rules.")], machine);
        files.Fail = null;
        // When
        await Run(keeper, [Item("scribe", "Rules.")], machine);
        // Then
        Assert.Null(files.Read(MemberRulesFiles.Rules("/h", Id, "gone")));
    }

    [Fact]
    public async Task Given_every_machine_offline_When_triggered_Then_the_after_step_is_not_run()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        var keeper = new RulesFilesKeeper();
        var passes = 0;
        // When
        await Run(keeper, [Item("scribe", "Rules.")], M("m1", files, online: false), _ => { passes++; return Task.CompletedTask; });
        // Then
        Assert.Equal(0, passes);
    }
}
