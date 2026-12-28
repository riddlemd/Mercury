using Mercury.Core.Groups;
using Mercury.Core.Groups.Store;

namespace Mercury.Tests;

public class GroupStoreMirrorRaceTests
{
    // Both mirrors stale after a board-section edit made while they were offline, then back online.
    private static async Task<(StoreWorld World, HermesGroupStore Store)> StaleMirrorsAsync()
    {
        var w = new StoreWorld();
        var store = await w.SeededAsync();
        w.Online["win"] = false;
        w.Online["lin"] = false;
        await store.RefreshAsync();
        Assert.True((await store.EditAsync(StoreWorld.Id, t => t.Replace("- Now: b", "- Now: b2", StringComparison.Ordinal), "board")).Ok);
        w.Online["win"] = true;
        w.Online["lin"] = true;
        return (w, store);
    }

    [Fact]
    public async Task Given_the_home_moves_to_a_newer_rev_while_mirrors_are_written_When_refreshing_Then_the_home_meta_is_not_rolled_back()
    {
        // Given
        var (w, store) = await StaleMirrorsAsync();
        var armed = true;
        w.Win.BeforeWrite += path =>
        {
            if (!armed || path != w.GroupPath(w.Win)) return;
            armed = false;
            w.Mac.Put(w.GroupPath(w.Mac), w.Mac.Read(w.GroupPath(w.Mac))!.Replace("Ship it.", "Theirs.", StringComparison.Ordinal));
            w.Mac.Put(w.MetaPath(w.Mac), (w.Meta(w.Mac) with { Rev = 3, InstanceName = "Mercury on desk", UpdatedAt = w.Now }).ToText());
        };

        // When
        await store.RefreshAsync();

        // Then
        Assert.False(armed);
        Assert.Equal(3, w.Meta(w.Mac).Rev);
        Assert.Equal("Mercury on desk", w.Meta(w.Mac).InstanceName);
    }

    [Fact]
    public async Task Given_the_home_moves_while_the_first_mirror_is_written_When_refreshing_Then_the_next_mirror_is_left_for_the_next_pass()
    {
        // Given
        var (w, store) = await StaleMirrorsAsync();
        var armed = true;
        w.Win.BeforeWrite += path =>
        {
            if (!armed || path != w.GroupPath(w.Win)) return;
            armed = false;
            w.Mac.Put(w.MetaPath(w.Mac), (w.Meta(w.Mac) with { Rev = 3, InstanceName = "Mercury on desk", UpdatedAt = w.Now }).ToText());
        };

        // When
        await store.RefreshAsync();

        // Then
        Assert.False(armed);
        Assert.Equal(1, w.Meta(w.Lin).Rev);
        Assert.DoesNotContain("b2", w.Lin.Read(w.GroupPath(w.Lin)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Given_the_home_moves_while_the_last_mirror_is_written_When_refreshing_Then_the_home_meta_is_not_rolled_back()
    {
        // Given
        var (w, store) = await StaleMirrorsAsync();
        var armed = true;
        w.Lin.BeforeWrite += path =>
        {
            if (!armed || path != w.GroupPath(w.Lin)) return;
            armed = false;
            w.Mac.Put(w.MetaPath(w.Mac), (w.Meta(w.Mac) with { Rev = 3, InstanceName = "Mercury on desk", UpdatedAt = w.Now }).ToText());
        };

        // When
        await store.RefreshAsync();

        // Then
        Assert.False(armed);
        Assert.Equal(3, w.Meta(w.Mac).Rev);
        Assert.Equal("Mercury on desk", w.Meta(w.Mac).InstanceName);
    }

    [Fact]
    public async Task Given_the_home_file_is_edited_directly_while_the_first_mirror_is_written_When_refreshing_Then_the_next_mirror_is_left_for_the_next_pass()
    {
        // Given
        var (w, store) = await StaleMirrorsAsync();
        var armed = true;
        w.Win.BeforeWrite += path =>
        {
            if (!armed || path != w.GroupPath(w.Win)) return;
            armed = false;
            w.Mac.Put(w.GroupPath(w.Mac), w.Mac.Read(w.GroupPath(w.Mac))!.Replace("Ship it.", "Theirs.", StringComparison.Ordinal));
        };

        // When
        await store.RefreshAsync();

        // Then
        Assert.False(armed);
        Assert.Equal(1, w.Meta(w.Lin).Rev);
        Assert.DoesNotContain("b2", w.Lin.Read(w.GroupPath(w.Lin)), StringComparison.Ordinal);
    }
}
