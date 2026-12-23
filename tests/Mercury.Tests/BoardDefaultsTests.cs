using Mercury.Core.Groups;
using Mercury.Core.Groups.Board;
using Mercury.Core.Settings;
using Mercury.Core.Shell;

namespace Mercury.Tests;

public class BoardDefaultsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "board-defaults-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static BoardConfig Board(string url, string? project = null) => new(BoardKind.Vikunja, url, project, 2, new Dictionary<string, string>());

    // ---- token fallback ----

    [Theory]
    [InlineData("http://tasks.example.com:443", "https://tasks.example.com")]
    [InlineData("https://tasks.example.com:80", "http://tasks.example.com")]
    public void Given_the_same_port_number_under_another_scheme_When_resolved_Then_the_default_token_is_never_used(string group, string defaults)
    {
        Assert.Equal(BoardTokenSource.None, BoardDefaults.Resolve(Board(group), null, "tok-default", defaults).Source);
    }

    [Fact]
    public void Given_a_board_switched_off_but_with_the_default_address_When_resolved_Then_the_default_token_is_not_used()
    {
        var off = new BoardConfig(BoardKind.None, "https://tasks.example.com", null, 2, new Dictionary<string, string>());

        Assert.Equal(BoardTokenSource.None, BoardDefaults.Resolve(off, null, "tok-default", "https://tasks.example.com").Source);
    }

    [Fact]
    public void Given_a_group_token_change_When_it_happens_Then_the_changed_event_names_that_group()
    {
        // Given
        var store = new BoardTokenStore(null);
        var keys = new List<string>();
        store.Changed += keys.Add;

        // When
        store.Set("crew-a1", "tok");

        // Then
        Assert.Equal(["crew-a1"], keys);
    }

    [Fact]
    public void Given_a_group_on_the_default_address_without_its_own_token_When_resolved_Then_the_default_token_is_used()
    {
        // Given / When
        var pick = BoardDefaults.Resolve(Board("https://tasks.example.com"), null, "tok-default", "https://tasks.example.com");

        // Then
        Assert.Equal("tok-default", pick.Token);
        Assert.Equal(BoardTokenSource.Default, pick.Source);
    }

    [Theory]
    [InlineData("https://TASKS.example.com/", "https://tasks.example.com")]
    [InlineData("tasks.example.com", "https://tasks.example.com")]
    [InlineData("  https://tasks.example.com  ", "https://Tasks.Example.com/")]
    public void Given_the_same_server_written_differently_When_resolved_Then_the_default_token_still_applies(string group, string defaults)
    {
        Assert.Equal(BoardTokenSource.Default, BoardDefaults.Resolve(Board(group), null, "tok-default", defaults).Source);
    }

    [Theory]
    [InlineData("https://other.example.com", "https://tasks.example.com")]
    [InlineData("https://tasks.example.com:8443", "https://tasks.example.com")]
    [InlineData("http://tasks.example.com", "https://tasks.example.com")]
    [InlineData("https://tasks.example.com/vikunja", "https://tasks.example.com")]
    [InlineData("https://tasks.example.com.evil.test", "https://tasks.example.com")]
    public void Given_a_group_on_another_server_When_resolved_Then_the_default_token_is_never_used(string group, string defaults)
    {
        // Given / When
        var pick = BoardDefaults.Resolve(Board(group), null, "tok-default", defaults);

        // Then
        Assert.Null(pick.Token);
        Assert.Equal(BoardTokenSource.None, pick.Source);
    }

    [Fact]
    public void Given_a_group_token_and_a_default_token_When_resolved_Then_the_group_token_wins()
    {
        // Given / When
        var pick = BoardDefaults.Resolve(Board("https://tasks.example.com"), "tok-group", "tok-default", "https://tasks.example.com");

        // Then
        Assert.Equal("tok-group", pick.Token);
        Assert.Equal(BoardTokenSource.Group, pick.Source);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Given_a_blank_default_token_When_resolved_Then_no_token(string? blank)
    {
        Assert.Equal(BoardTokenSource.None, BoardDefaults.Resolve(Board("https://tasks.example.com"), null, blank, "https://tasks.example.com").Source);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Given_no_default_address_When_resolved_Then_the_default_token_is_not_used_for_a_group_without_one(string? address)
    {
        Assert.Equal(BoardTokenSource.None, BoardDefaults.Resolve(Board("https://tasks.example.com"), null, "tok-default", address).Source);
    }

    [Fact]
    public void Given_a_group_without_a_board_When_resolved_Then_the_default_token_is_not_used()
    {
        Assert.Equal(BoardTokenSource.None, BoardDefaults.Resolve(BoardConfig.None, null, "tok-default", "https://tasks.example.com").Source);
        Assert.Equal(BoardTokenSource.None, BoardDefaults.Resolve(null, null, "tok-default", "https://tasks.example.com").Source);
    }

    [Fact]
    public void Given_a_blank_group_token_When_resolved_Then_it_counts_as_none_and_the_default_may_apply()
    {
        Assert.Equal(BoardTokenSource.Default, BoardDefaults.Resolve(Board("https://tasks.example.com"), "  ", "tok-default", "https://tasks.example.com").Source);
    }

    // ---- prefill ----

    [Fact]
    public void Given_an_empty_board_form_When_prefilled_Then_address_and_interval_come_from_the_defaults_and_the_project_stays_empty()
    {
        // Given
        var defaults = new CollabDefaults { BoardUrl = "tasks.example.com", BoardEvery = 15 };

        // When
        var fields = BoardDefaults.Prefill("", "", "2", defaults);

        // Then
        Assert.Equal(("https://tasks.example.com", "", "15"), (fields.Url, fields.Project, fields.Every));
    }

    [Fact]
    public void Given_a_form_with_an_address_When_prefilled_Then_nothing_is_overwritten()
    {
        // Given
        var defaults = new CollabDefaults { BoardUrl = "https://tasks.example.com", BoardEvery = 15 };

        // When
        var fields = BoardDefaults.Prefill("https://mine.example", "", "30", defaults);

        // Then
        Assert.Equal(("https://mine.example", "", "30"), (fields.Url, fields.Project, fields.Every));
    }

    [Fact]
    public void Given_a_form_with_only_a_project_When_prefilled_Then_it_is_left_alone()
    {
        var fields = BoardDefaults.Prefill("", "9", "2", new CollabDefaults { BoardUrl = "https://tasks.example.com", BoardEvery = 15 });

        Assert.Equal(("", "9", "2"), (fields.Url, fields.Project, fields.Every));
    }

    [Fact]
    public void Given_no_defaults_When_an_empty_form_is_prefilled_Then_it_stays_empty_with_the_default_interval()
    {
        var fields = BoardDefaults.Prefill("", "", "", new CollabDefaults());

        Assert.Equal(("", "", BoardConfig.DefaultEvery.ToString()), (fields.Url, fields.Project, fields.Every));
    }

    [Fact]
    public void Given_a_saved_interval_outside_the_range_When_prefilled_Then_the_default_interval_is_used()
    {
        Assert.Equal(BoardConfig.DefaultEvery.ToString(), BoardDefaults.Prefill("", "", "", new CollabDefaults { BoardEvery = 99999 }).Every);
    }

    // ---- validating the defaults as typed ----

    [Fact]
    public void Given_a_blank_default_address_When_checked_Then_it_is_fine_since_the_default_is_optional()
    {
        Assert.False(BoardDefaults.Check("", "2").Any);
    }

    [Fact]
    public void Given_a_bad_address_and_interval_When_checked_Then_each_is_reported_like_the_group_form()
    {
        // When
        var errors = BoardDefaults.Check("ftp://x", "0");

        // Then
        Assert.NotNull(errors.Url);
        Assert.NotNull(errors.Every);
    }

    [Fact]
    public void Given_good_values_When_checked_Then_no_error()
    {
        Assert.False(BoardDefaults.Check("tasks.example.com", "1440").Any);
    }

    // ---- the reserved token key ----

    [Fact]
    public void Given_a_default_token_When_a_group_token_is_set_and_removed_Then_the_default_is_untouched()
    {
        // Given
        var store = new BoardTokenStore(Path.Combine(_dir, "board-tokens.json"));
        store.SetDefault("tok-default");
        store.Set("crew-a1", "tok-group");

        // When
        store.Set("crew-a1", null);

        // Then
        Assert.Equal("tok-default", store.GetDefault());
        Assert.Null(store.Get("crew-a1"));
    }

    [Fact]
    public void Given_the_reserved_key_When_used_as_a_group_key_Then_it_is_refused_and_reads_nothing()
    {
        // Given
        var store = new BoardTokenStore(Path.Combine(_dir, "board-tokens.json"));
        store.SetDefault("tok-default");

        // When / Then
        Assert.Null(store.Get(BoardDefaults.TokenKey));
        Assert.Throws<ArgumentException>(() => store.Set(BoardDefaults.TokenKey, "tok-evil"));
        Assert.Equal("tok-default", store.GetDefault());
    }

    [Fact]
    public void Given_a_default_token_When_removed_Then_group_tokens_stay_and_the_file_forgets_it()
    {
        // Given
        var path = Path.Combine(_dir, "board-tokens.json");
        var store = new BoardTokenStore(path);
        store.Set("crew-a1", "tok-group");
        store.SetDefault("tok-default");

        // When
        store.SetDefault(" ");

        // Then
        Assert.Null(new BoardTokenStore(path).GetDefault());
        Assert.Equal("tok-group", new BoardTokenStore(path).Get("crew-a1"));
        Assert.DoesNotContain("tok-default", File.ReadAllText(path));
    }

    [Fact]
    public void Given_a_default_token_When_read_by_a_new_store_Then_it_comes_back()
    {
        var path = Path.Combine(_dir, "board-tokens.json");
        new BoardTokenStore(path).SetDefault("tok-default");

        Assert.Equal("tok-default", new BoardTokenStore(path).GetDefault());
    }

    [Fact]
    public void Given_a_default_token_change_When_it_happens_Then_the_changed_event_names_the_reserved_key()
    {
        // Given
        var store = new BoardTokenStore(null);
        var keys = new List<string>();
        store.Changed += keys.Add;

        // When
        store.SetDefault("tok");

        // Then
        Assert.Equal([BoardDefaults.TokenKey], keys);
    }

    // ---- CollabDefaults round trip ----

    [Fact]
    public void Given_a_layout_saved_with_a_default_project_When_loaded_Then_it_loads_and_keeps_the_other_board_defaults()
    {
        // Given
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "layout.json");
        File.WriteAllText(path, "{\"Collab\":{\"BoardUrl\":\"https://tasks.example.com\",\"BoardProject\":\"7\",\"BoardEvery\":30}}");

        // When
        var collab = new ShellLayoutStore(path).Layout.Collab;

        // Then
        Assert.Equal(("https://tasks.example.com", 30), (collab.BoardUrl, collab.BoardEvery));
    }

    [Fact]
    public void Given_a_layout_from_before_boards_When_loaded_Then_the_board_defaults_are_empty_and_the_interval_is_the_default()
    {
        // Given
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "layout.json");
        File.WriteAllText(path, "{\"Collab\":{\"MarkBroadcast\":false}}");

        // When
        var collab = new ShellLayoutStore(path).Layout.Collab;

        // Then
        Assert.Equal("", collab.BoardUrl);
        Assert.Equal(BoardConfig.DefaultEvery, collab.BoardEvery);
        Assert.False(collab.MarkBroadcast);
    }

    [Fact]
    public void Given_board_defaults_When_saved_and_loaded_Then_they_come_back()
    {
        // Given
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "layout.json");
        new ShellLayoutStore(path).Update(l => l with { Collab = l.Collab with { BoardUrl = "https://tasks.example.com", BoardEvery = 30 } });

        // When
        var collab = new ShellLayoutStore(path).Layout.Collab;

        // Then
        Assert.Equal(("https://tasks.example.com", 30), (collab.BoardUrl, collab.BoardEvery));
    }

    [Fact]
    public void Given_board_defaults_When_shared_between_Mercurys_and_read_back_Then_they_survive_and_no_token_is_in_the_text()
    {
        // Given
        var doc = new Mercury.Core.Groups.Store.SharedSettingsDoc(3, new CollabDefaults { BoardUrl = "https://tasks.example.com", BoardEvery = 30 }, "me", null);

        // When
        var text = Mercury.Core.Groups.Store.SharedSettings.ToText(doc);
        var back = Mercury.Core.Groups.Store.SharedSettings.Parse(text)!.Collab;

        // Then
        Assert.Equal(("https://tasks.example.com", 30), (back.BoardUrl, back.BoardEvery));
    }

    [Fact]
    public void Given_a_shared_copy_from_before_boards_When_read_Then_the_board_defaults_are_empty()
    {
        // Given
        var old = "{\"rev\":2,\"updated_by\":\"me\",\"collab\":{\"Handoff\":false}}";

        // When
        var collab = Mercury.Core.Groups.Store.SharedSettings.Parse(old)!.Collab;

        // Then
        Assert.False(collab.Handoff);
        Assert.Equal("", collab.BoardUrl);
        Assert.Equal(BoardConfig.DefaultEvery, collab.BoardEvery);
    }

    // ---- the catalog ----

    [Fact]
    public void Given_the_catalog_When_listed_Then_Boards_follows_Collab_Groups_with_address_interval_and_token()
    {
        // Given
        var keys = SettingsCatalog.Areas.Select(a => a.Key).ToList();
        var boards = SettingsCatalog.Areas.Single(a => a.Key == "boards");

        // Then
        Assert.Equal(keys.IndexOf("collab-groups") + 1, keys.IndexOf("boards"));
        Assert.Equal(SettingsScope.App, boards.Scope);
        Assert.Equal(["boards-address", "boards-every", "boards-token"], boards.Panels.SelectMany(p => p.Rows).Select(r => r.Key));
        Assert.Equal("Vikunja defaults", Assert.Single(boards.Panels).Title);
    }

    [Theory]
    [InlineData("vikunja")]
    [InlineData("board")]
    [InlineData("token")]
    [InlineData("kanban")]
    public void Given_a_word_people_search_by_When_searched_Then_the_Boards_rows_are_found(string word)
    {
        var rows = SettingsSearch.Filter(SettingsCatalog.Areas, word).Where(s => s.Area.Key == "boards").SelectMany(s => s.Panels).SelectMany(p => p.Rows).Select(r => r.Key);

        Assert.Contains("boards-token", rows);
    }
}
