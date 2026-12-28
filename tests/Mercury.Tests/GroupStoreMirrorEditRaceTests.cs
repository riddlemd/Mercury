using Mercury.Core.Groups;
using Mercury.Core.Groups.Store;

namespace Mercury.Tests;

public class GroupStoreMirrorEditRaceTests
{
    private const string BotEdit = "- Now: written by the bot";

    private static string WithBotEdit(string text) => text.Replace("- Now: b", BotEdit, StringComparison.Ordinal);

    // A store whose Bo machine's bot edits its own section just after the commit read that machine's copy.
    private static async Task<HermesGroupStore> SlippingStoreAsync(StoreWorld w)
    {
        var store = await w.SeededAsync();
        var armed = true;
        w.Win.AfterRead += path =>
        {
            if (!armed || path != w.GroupPath(w.Win)) return;
            armed = false;
            w.Win.Put(path, WithBotEdit(w.Win.Read(path)!));
        };
        return store;
    }

    [Fact]
    public async Task Given_a_bot_edits_its_mirror_after_the_commit_read_it_When_the_commit_copies_Then_the_bots_edit_is_not_overwritten()
    {
        // Given
        var w = new StoreWorld();
        var store = await SlippingStoreAsync(w);

        // When
        var result = await store.EditAsync(StoreWorld.Id, t => GroupFileEditor.SetHeader(t, "Studio", "Mine.", null), "settings");

        // Then
        Assert.True(result.Ok, result.Refusal);
        Assert.Contains(BotEdit, w.Win.Read(w.GroupPath(w.Win)), StringComparison.Ordinal);
        Assert.Contains("goal: Mine.", w.Lin.Read(w.GroupPath(w.Lin)), StringComparison.Ordinal);
        Assert.Contains("not copied to win", w.Mac.Read(StorePaths.Activity(w.Mac.Home, StoreWorld.Id)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Given_a_commit_left_a_bots_late_edit_alone_When_the_store_refreshes_Then_the_edit_reaches_the_home()
    {
        // Given
        var w = new StoreWorld();
        var store = await SlippingStoreAsync(w);
        await store.EditAsync(StoreWorld.Id, t => GroupFileEditor.SetHeader(t, "Studio", "Mine.", null), "settings");

        // When
        await store.RefreshAsync();

        // Then
        Assert.Contains(BotEdit, w.Mac.Read(w.GroupPath(w.Mac)), StringComparison.Ordinal);
        Assert.Contains("goal: Mine.", w.Mac.Read(w.GroupPath(w.Mac)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Given_a_bot_edits_its_mirror_while_a_stale_mirror_refresh_runs_When_it_copies_Then_the_bots_edit_is_not_overwritten()
    {
        // Given: Bo's machine is stale after a home edit, and its bot edits the old copy just before the refresh writes it
        var w = new StoreWorld();
        var store = await w.SeededAsync();
        w.Online["win"] = false;
        await store.RefreshAsync();
        await store.EditAsync(StoreWorld.Id, t => GroupFileEditor.SetHeader(t, "Studio", "Mine.", null), "settings");
        w.Online["win"] = true;
        var armed = true;
        w.Win.Fail = (op, _) =>
        {
            if (!armed || op != "mkdir") return null;
            armed = false;
            var file = w.GroupPath(w.Win);
            w.Win.Put(file, WithBotEdit(w.Win.Read(file)!));
            return null;
        };

        // When
        await store.RefreshAsync();

        // Then
        Assert.False(armed);
        Assert.Contains(BotEdit, w.Win.Read(w.GroupPath(w.Win)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Given_a_bot_edited_its_mirror_before_the_commit_read_it_When_the_commit_copies_Then_the_mirror_gets_the_merged_text()
    {
        // Given: the edit lands after the store's last read but before the commit's own read, so the commit folds it in
        var w = new StoreWorld();
        var store = await w.SeededAsync();
        w.Win.Put(w.GroupPath(w.Win), WithBotEdit(w.Win.Read(w.GroupPath(w.Win))!));

        // When
        var result = await store.EditAsync(StoreWorld.Id, t => GroupFileEditor.SetHeader(t, "Studio", "Mine.", null), "settings");

        // Then
        Assert.True(result.Ok, result.Refusal);
        Assert.Contains(BotEdit, w.Mac.Read(w.GroupPath(w.Mac)), StringComparison.Ordinal);
        Assert.Equal(w.Mac.Read(w.GroupPath(w.Mac)), w.Win.Read(w.GroupPath(w.Win)));
    }
}
