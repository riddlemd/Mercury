using Mercury.Core.Groups;
using Mercury.Core.Groups.Store;

namespace Mercury.Tests;

/// <summary>A machine with no group member keeps a read-only copy of the group (so its agents know the group exists), through the same
/// mirror writes the member machines get; the copy is marked in its meta and is never merged back or treated as a home.</summary>
public class GroupStoreReadOnlyCopyTests
{
    private const string TwoMembers = "---\ngroup: Studio\ngoal: Ship it.\nleader: Ann\nmembers:\n  - name: Ann\n    profile: ann\n    machine: mac\n  - name: Bo\n    profile: bo\n    machine: win\n---\n# Rules\n\nBe brief.\n\n## Board\n### Ann\n- Now: a\n\n### Bo\n- Now: b\n";

    private sealed class World
    {
        public readonly StoreWorld Inner = new();
        public bool LinWantsCopies = true;
        public bool WinWantsCopies = true;

        public IReadOnlyList<StoreMachine> Machines =>
        [
            new("local", "This device", "mac", true, Inner.Online["local"], Inner.Mac, ["mac.local"]) { WantsCopies = true },
            new("win", "win", "win", false, Inner.Online["win"], Inner.Win) { WantsCopies = WinWantsCopies },
            new("lin", "lin", "lin", false, Inner.Online["lin"], Inner.Lin) { WantsCopies = LinWantsCopies },
        ];

        public HermesGroupStore Store() => new(() => Machines, () => new InstanceIdentity("i-a", "Mercury on mac"), () => Inner.Now);

        public async Task<HermesGroupStore> SeededAsync()
        {
            var store = Store();
            Assert.Null(await store.CreateAsync(TwoMembers, "local", () => "abc123"));
            await store.RefreshAsync();
            return store;
        }
    }

    [Fact]
    public async Task Given_a_machine_with_no_member_that_wants_copies_When_a_group_is_created_Then_it_holds_a_mirror_marked_read_only()
    {
        // Given
        var w = new World();

        // When
        await w.SeededAsync();

        // Then: the text is the home's, the meta says what the copy is, and no members folder or rules file is made there
        var inner = w.Inner;
        Assert.Equal(inner.Mac.Read(inner.GroupPath(inner.Mac)), inner.Lin.Read(inner.GroupPath(inner.Lin)));
        var meta = inner.Meta(inner.Lin);
        Assert.Equal(1, meta.Rev);
        Assert.True(meta.ReadOnlyCopy);
        Assert.Contains("\"mirror\": \"read-only\"", inner.Lin.Read(inner.MetaPath(inner.Lin)), StringComparison.Ordinal);
        Assert.Null(inner.Lin.Read(StorePaths.Join(StorePaths.GroupDir(inner.Lin.Home, StoreWorld.Id), "members", "ann.md")));
    }

    [Fact]
    public async Task Given_member_machines_and_the_home_When_the_group_is_created_Then_their_metas_are_not_marked_read_only()
    {
        // Given / When
        var w = new World();
        await w.SeededAsync();

        // Then
        Assert.False(w.Inner.Meta(w.Inner.Mac).ReadOnlyCopy);
        Assert.False(w.Inner.Meta(w.Inner.Win).ReadOnlyCopy);
    }

    [Fact]
    public async Task Given_a_new_group_When_it_is_written_Then_the_copy_machine_holds_it_at_once_not_only_after_a_sync()
    {
        // Given
        var w = new World();

        // When: no refresh after the create, so only the create's own writes count
        Assert.Null(await w.Store().CreateAsync(TwoMembers, "local", () => "abc123"));

        // Then
        Assert.True(w.Inner.Meta(w.Inner.Lin).ReadOnlyCopy);
        Assert.Equal(w.Inner.Mac.Read(w.Inner.GroupPath(w.Inner.Mac)), w.Inner.Lin.Read(w.Inner.GroupPath(w.Inner.Lin)));
    }

    [Fact]
    public async Task Given_a_machine_that_wants_copies_but_holds_none_of_a_group_When_that_group_is_edited_Then_the_write_reaches_it_too()
    {
        // Given: Studio written while Lin did not want copies; Lin then wants them, and a store pass that only reads (another group's
        // creation) has seen that, so the edit's own write must include it
        var w = new World { LinWantsCopies = false };
        var store = await w.SeededAsync();
        w.LinWantsCopies = true;
        Assert.Null(await store.CreateAsync(TwoMembers.Replace("Studio", "Other", StringComparison.Ordinal), "local", () => "def456"));
        Assert.Null(w.Inner.Lin.Read(w.Inner.GroupPath(w.Inner.Lin)));

        // When
        var result = await store.EditAsync(StoreWorld.Id, t => GroupFileEditor.SetHeader(t, "Studio", "Ship it soon.", null), "settings");

        // Then
        Assert.True(result.Ok, result.Refusal);
        Assert.Equal(w.Inner.Mac.Read(w.Inner.GroupPath(w.Inner.Mac)), w.Inner.Lin.Read(w.Inner.GroupPath(w.Inner.Lin)));
        Assert.Equal(2, w.Inner.Meta(w.Inner.Lin).Rev);
    }

    [Fact]
    public async Task Given_a_machine_that_does_not_want_copies_When_a_group_is_created_Then_it_gets_none()
    {
        // Given
        var w = new World { LinWantsCopies = false };

        // When
        await w.SeededAsync();

        // Then
        Assert.Null(w.Inner.Lin.Read(w.Inner.GroupPath(w.Inner.Lin)));
    }

    [Fact]
    public async Task Given_a_machine_that_becomes_plugin_ready_later_When_a_sync_runs_Then_it_gets_the_copy_at_the_current_rev_without_a_new_one()
    {
        // Given: a group already at rev 2, a machine that did not want copies until now
        var w = new World { LinWantsCopies = false };
        var store = await w.SeededAsync();
        await store.EditAsync(StoreWorld.Id, t => GroupFileEditor.SetHeader(t, "Studio", "Ship it soon.", null), "settings");

        // When
        w.LinWantsCopies = true;
        await store.RefreshAsync();

        // Then
        var inner = w.Inner;
        Assert.Equal(inner.Mac.Read(inner.GroupPath(inner.Mac)), inner.Lin.Read(inner.GroupPath(inner.Lin)));
        Assert.Equal(2, inner.Meta(inner.Lin).Rev);
        Assert.True(inner.Meta(inner.Lin).ReadOnlyCopy);
        Assert.Equal(2, inner.Meta(inner.Mac).Rev);
    }

    [Fact]
    public async Task Given_a_copy_whose_file_was_edited_there_When_the_group_changes_Then_the_copy_is_overwritten_not_skipped_or_merged()
    {
        // Given
        var w = new World();
        var store = await w.SeededAsync();
        w.Inner.Lin.Put(w.Inner.GroupPath(w.Inner.Lin), w.Inner.Lin.Read(w.Inner.GroupPath(w.Inner.Lin))!.Replace("Be brief.", "Be loud.", StringComparison.Ordinal));

        // When
        var result = await store.EditAsync(StoreWorld.Id, t => GroupFileEditor.SetHeader(t, "Studio", "Ship it soon.", null), "settings");

        // Then
        Assert.True(result.Ok, result.Refusal);
        var copy = w.Inner.Lin.Read(w.Inner.GroupPath(w.Inner.Lin))!;
        Assert.Contains("Be brief.", copy, StringComparison.Ordinal);
        Assert.DoesNotContain("Be loud.", copy, StringComparison.Ordinal);
        Assert.Equal(2, w.Inner.Meta(w.Inner.Lin).Rev);
    }

    [Fact]
    public async Task Given_a_read_only_copy_When_the_store_reads_Then_it_is_neither_a_rival_nor_a_home_and_the_group_stays_editable()
    {
        // Given / When
        var w = new World();
        var store = await w.SeededAsync();

        // Then
        var g = Assert.Single(store.Groups);
        Assert.True(g.Editable);
        Assert.Equal("local", g.HomeMachineId);
        Assert.Empty(g.Rivals);
        Assert.Contains("lin", g.CopyMachines);
        Assert.Empty(g.StaleMachines);
    }

    [Fact]
    public async Task Given_a_read_only_copy_When_its_machine_is_made_home_Then_the_new_home_is_not_marked_read_only()
    {
        // Given
        var w = new World();
        var store = await w.SeededAsync();

        // When
        var result = await store.MakeHomeAsync(StoreWorld.Id, "lin");

        // Then
        Assert.True(result.Ok, result.Refusal);
        Assert.False(w.Inner.Meta(w.Inner.Lin).ReadOnlyCopy);
        Assert.False(w.Inner.Meta(w.Inner.Mac).ReadOnlyCopy);
    }

    [Fact]
    public async Task Given_a_member_added_on_a_copy_machine_When_the_group_is_written_Then_its_copy_is_an_ordinary_mirror()
    {
        // Given
        var w = new World();
        var store = await w.SeededAsync();

        // When
        var result = await store.EditAsync(StoreWorld.Id, t => t.Replace("  - name: Bo\n    profile: bo\n    machine: win\n", "  - name: Bo\n    profile: bo\n    machine: win\n  - name: Cy\n    profile: cy\n    machine: lin\n", StringComparison.Ordinal), "add-member");

        // Then
        Assert.True(result.Ok, result.Refusal);
        Assert.False(w.Inner.Meta(w.Inner.Lin).ReadOnlyCopy);
    }

    [Fact]
    public void Given_the_read_only_flag_When_the_meta_is_written_and_read_Then_it_round_trips_and_is_absent_when_not_set()
    {
        // Given
        var meta = new GroupMeta("g", 3, "i", "Mercury on mac", null, null, new Dictionary<string, string>());

        // When / Then
        Assert.DoesNotContain("mirror", meta.ToText(), StringComparison.Ordinal);
        var marked = GroupMeta.Parse((meta with { ReadOnlyCopy = true }).ToText())!;
        Assert.True(marked.ReadOnlyCopy);
        Assert.False(GroupMeta.Parse(meta.ToText())!.ReadOnlyCopy);
    }

    [Fact]
    public async Task Given_a_copy_machine_that_is_offline_When_a_group_is_created_Then_nothing_is_written_there_and_the_next_sync_after_it_returns_adds_it()
    {
        // Given
        var w = new World();
        w.Inner.Online["lin"] = false;
        var store = await w.SeededAsync();
        Assert.Null(w.Inner.Lin.Read(w.Inner.GroupPath(w.Inner.Lin)));

        // When
        w.Inner.Online["lin"] = true;
        await store.RefreshAsync();

        // Then
        Assert.True(w.Inner.Meta(w.Inner.Lin).ReadOnlyCopy);
        Assert.Equal(w.Inner.Mac.Read(w.Inner.GroupPath(w.Inner.Mac)), w.Inner.Lin.Read(w.Inner.GroupPath(w.Inner.Lin)));
    }
}
