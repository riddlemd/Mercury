using Mercury.Core.Groups;
using Mercury.Core.Groups.Store;

namespace Mercury.Tests;

public class GroupStoreCommitRaceTests
{
    [Fact]
    public async Task Given_the_home_file_changes_while_mirrors_are_read_When_committing_Then_it_is_refused_and_the_other_edit_stays()
    {
        // Given: a seeded group whose home file is edited by someone else during the mirror reads
        var w = new StoreWorld();
        var store = await w.SeededAsync();
        var theirs = StoreWorld.Text + "\nTheirs.\n";
        var armed = true;
        w.Win.AfterRead += path =>
        {
            if (!armed || path != w.GroupPath(w.Win)) return;
            armed = false;
            w.Mac.Put(w.GroupPath(w.Mac), theirs);
        };

        // When
        var result = await store.EditAsync(StoreWorld.Id, t => GroupFileEditor.SetHeader(t, "Studio", "Mine.", null), "settings");

        // Then
        Assert.False(result.Ok);
        Assert.NotNull(result.Conflict);
        Assert.Equal(theirs, w.Mac.Read(w.GroupPath(w.Mac)));
    }

    [Fact]
    public async Task Given_the_home_meta_moves_while_mirrors_are_read_When_committing_Then_it_is_refused_and_the_group_file_is_untouched()
    {
        // Given: another Mercury commits rev 2 (meta only) during the mirror reads
        var w = new StoreWorld();
        var store = await w.SeededAsync();
        var before = w.Mac.Read(w.GroupPath(w.Mac));
        var armed = true;
        w.Win.AfterRead += path =>
        {
            if (!armed || path != w.GroupPath(w.Win)) return;
            armed = false;
            w.Mac.Put(w.MetaPath(w.Mac), (w.Meta(w.Mac) with { Rev = 2, InstanceName = "Mercury on desk", UpdatedAt = w.Now }).ToText());
        };

        // When
        var result = await store.EditAsync(StoreWorld.Id, t => GroupFileEditor.SetHeader(t, "Studio", "Mine.", null), "settings");

        // Then
        Assert.False(result.Ok);
        Assert.Equal("Mercury on desk", result.Conflict!.By);
        Assert.Equal(before, w.Mac.Read(w.GroupPath(w.Mac)));
    }
}
