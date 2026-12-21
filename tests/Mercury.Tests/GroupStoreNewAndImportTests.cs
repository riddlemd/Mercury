using Mercury.Core.Groups;
using Mercury.Core.Groups.Store;

namespace Mercury.Tests;

/// <summary>New group… and Import group file… against in-memory machines: the group store is the only source.</summary>
public class GroupStoreNewAndImportTests
{
    [Fact]
    public async Task Given_connected_machines_When_a_group_is_made_Then_it_is_written_home_first_with_its_home_on_this_machine_and_a_create_entry()
    {
        // Given
        var w = new StoreWorld();
        var store = w.Store();

        // When
        var made = await store.CreateNewAsync("My Studio", "Ship it", "acme/studio", new CollabDefaults(), () => "abc123");
        await store.RefreshAsync();

        // Then
        Assert.Null(made.Error);
        Assert.Equal("my-studio-abc123", made.Key);
        Assert.Equal("mac", made.Home);
        var group = Assert.Single(store.Groups);
        Assert.Equal(("my-studio-abc123", "mac", "My Studio"), (group.Key, group.Home, group.Group!.Name));
        Assert.Contains("home: mac\n", w.Mac.Read(StorePaths.GroupFile(w.Mac.Home, "my-studio-abc123")), StringComparison.Ordinal);
        Assert.Empty(w.Win.Paths);
        Assert.Equal("create", Assert.Single(await store.ActivityAsync("my-studio-abc123")).Action);
        Assert.Contains("Ship it", group.Text, StringComparison.Ordinal);
        Assert.Contains("How to work together", group.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Given_this_machine_offline_When_a_group_is_made_Then_the_first_connected_machine_holds_it()
    {
        // Given
        var w = new StoreWorld();
        w.Online["local"] = false;
        var store = w.Store();

        // When
        var made = await store.CreateNewAsync("Lab", null, null, new CollabDefaults(), () => "abc123");

        // Then
        Assert.Null(made.Error);
        Assert.Equal("win", made.Home);
        Assert.Empty(w.Mac.Paths);
        Assert.True(w.Win.Exists(StorePaths.GroupFile(w.Win.Home, "lab-abc123")));
    }

    [Fact]
    public async Task Given_no_machine_can_hold_a_store_When_a_group_is_made_Then_it_is_refused_with_a_clear_message_and_nothing_is_written()
    {
        // Given
        var w = new StoreWorld();
        w.Online["local"] = w.Online["win"] = w.Online["lin"] = false;
        var store = w.Store();

        // When
        var made = await store.CreateNewAsync("Lab", null, null, new CollabDefaults(), () => "abc123");

        // Then
        Assert.Null(made.Key);
        Assert.Equal(HermesGroupStore.NoMachineForStore, made.Error);
        Assert.Contains("No machine can hold the group store", made.Error, StringComparison.Ordinal);
        Assert.Empty(w.Mac.Paths);
        Assert.Empty(w.Win.Paths);
        Assert.Empty(w.Lin.Paths);
    }

    [Theory]
    [InlineData(true, true, true, "local")]
    [InlineData(false, true, true, "win")]
    [InlineData(false, false, true, "lin")]
    [InlineData(false, false, false, null)]
    public void Given_which_machines_answer_When_asking_where_a_new_group_would_live_Then_this_machine_comes_first_then_the_first_connected_and_none_means_no_store(bool local, bool win, bool lin, string? expected)
    {
        // Given
        var w = new StoreWorld();
        (w.Online["local"], w.Online["win"], w.Online["lin"]) = (local, win, lin);

        // When
        var home = w.Store().HomeForNew();

        // Then
        Assert.Equal(expected, home?.Id);
    }

    [Fact]
    public void Given_this_machine_listed_after_another_When_asking_where_a_new_group_would_live_Then_this_machine_still_comes_first()
    {
        // Given
        var w = new StoreWorld();
        var store = new HermesGroupStore(() => [.. w.Machines.Skip(1), w.Machines[0]], () => new InstanceIdentity("i-a", "Mercury on mac"));

        // When
        var home = store.HomeForNew();

        // Then
        Assert.Equal("local", home?.Id);
    }

    [Fact]
    public async Task Given_a_picked_file_whose_name_has_no_letters_When_read_Then_it_still_gets_a_usable_key()
    {
        // Given
        var dir = Directory.CreateTempSubdirectory("mercury-import-").FullName;
        try
        {
            var picked = Path.Combine(dir, "!!!.md");
            await File.WriteAllTextAsync(picked, StoreWorld.Text);

            // When
            var files = await GroupFileImport.ReadAsync([picked]);

            // Then
            Assert.Equal("group", Assert.Single(files).Key);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Given_a_group_read_again_When_the_last_member_is_added_or_dropped_Then_it_is_not_the_same_content(bool added)
    {
        // Given
        var w = new StoreWorld();
        var store = await w.SeededAsync();
        var text = store.Groups.Single().Text;
        var group = GroupFileParser.Parse(text, "g.md").Group!;
        var more = GroupFileParser.Parse(text.Replace("  - name: Cy\n    profile: cy\n    machine: lin\n", "", StringComparison.Ordinal), "g.md").Group!;

        // When / Then
        Assert.False(added ? more.SameContent(group) : group.SameContent(more));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("!!!")]
    public async Task Given_a_name_without_letters_or_digits_When_a_group_is_made_Then_it_is_refused_and_nothing_is_written(string name)
    {
        // Given
        var w = new StoreWorld();
        var store = w.Store();

        // When
        var made = await store.CreateNewAsync(name, null, null, new CollabDefaults(), () => "abc123");

        // Then
        Assert.NotNull(made.Error);
        Assert.Empty(w.Mac.Paths);
    }

    [Fact]
    public async Task Given_a_picked_group_file_When_imported_Then_it_is_planned_with_the_writes_listed_and_lands_in_the_store_under_the_file_name_with_the_file_untouched()
    {
        // Given: a file the person picked (a temp file stands in for the picker's choice)
        var dir = Directory.CreateTempSubdirectory("mercury-import-").FullName;
        try
        {
            var picked = Path.Combine(dir, "Studio Notes.md");
            await File.WriteAllTextAsync(picked, StoreWorld.Text);
            var w = new StoreWorld();
            var store = w.Store();

            // When
            var files = await GroupFileImport.ReadAsync([picked]);
            var plan = await store.PlanImportAsync(files, () => "abc123");
            var results = await store.ImportAsync(plan);
            await store.RefreshAsync();

            // Then
            Assert.Equal("studio-notes", Assert.Single(files).Key);
            var item = Assert.Single(plan);
            Assert.Null(item.Problem);
            Assert.Equal(["This device", "win", "lin"], item.Writes.Select(x => x.Machine));
            Assert.All(results, r => Assert.Null(r.Problem));
            var group = Assert.Single(store.Groups);
            Assert.Equal("studio-notes", group.Key);
            Assert.Equal("studio-abc123", group.Id);
            Assert.True(w.Win.Exists(StorePaths.GroupFile(w.Win.Home, "studio-abc123")));
            Assert.Equal("import", Assert.Single(await store.ActivityAsync("studio-abc123")).Action);
            Assert.Equal(StoreWorld.Text, await File.ReadAllTextAsync(picked));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Given_picked_files_that_clash_or_cannot_be_read_When_read_Then_keys_are_made_unique_and_the_unreadable_one_is_planned_as_a_problem()
    {
        // Given
        var dir = Directory.CreateTempSubdirectory("mercury-import-").FullName;
        try
        {
            var a = Path.Combine(dir, "a");
            Directory.CreateDirectory(a);
            var first = Path.Combine(dir, "lab.md");
            var second = Path.Combine(a, "lab.md");
            await File.WriteAllTextAsync(first, StoreWorld.Text);
            await File.WriteAllTextAsync(second, StoreWorld.Text);
            var missing = Path.Combine(dir, "gone.md");

            // When
            var files = await GroupFileImport.ReadAsync([first, second, missing]);
            var plan = await new StoreWorld().Store().PlanImportAsync(files, () => "abc123");

            // Then
            Assert.Equal(["lab", "lab-2", "gone"], files.Select(f => f.Key));
            Assert.Equal("", files[2].Text);
            Assert.Null(plan[0].Problem);
            Assert.Contains("can't be read", plan[2].Problem, StringComparison.Ordinal);
        }
        finally { Directory.Delete(dir, true); }
    }
}
