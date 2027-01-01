using System.Text.Json.Nodes;
using Mercury.Core.Agents;
using Mercury.Core.Gateway;
using Mercury.Core.Settings;

namespace Mercury.Tests;

public class SettingsCatalogTests
{
    [Fact]
    public void Given_the_catalog_When_its_panels_are_listed_Then_no_panel_key_repeats_within_an_area()
    {
        // The page keys each panel by its key: a repeat throws inside the renderer and freezes the window.
        foreach (var area in SettingsCatalog.Areas)
            Assert.Equal(area.Panels.Count, area.Panels.Select(p => p.Key).Distinct().Count());
    }

    [Fact]
    public void Given_the_catalog_When_every_row_is_listed_Then_no_key_repeats()
    {
        // Given
        var rows = SettingsCatalog.Areas.Concat(AgentSettingsCatalog.Areas).SelectMany(a => a.Panels).SelectMany(p => p.Rows).Select(r => r.Key).ToList();

        // When
        var repeated = rows.GroupBy(k => k).Where(g => g.Count() > 1).Select(g => g.Key).ToList();

        // Then
        Assert.Empty(repeated);
        Assert.Contains("auto-archive", rows);
    }

    [Fact]
    public void Given_the_app_settings_When_listed_Then_no_agent_setting_is_there_and_each_agent_page_has_them()
    {
        // Given
        static List<string> Keys(IReadOnlyList<SettingsArea> areas) => [.. areas.SelectMany(a => a.Panels).SelectMany(p => p.Rows).Select(r => r.Key)];

        // When
        var app = Keys(SettingsCatalog.Areas);
        var agent = Keys(AgentSettingsCatalog.Areas);

        // Then
        Assert.DoesNotContain(SettingsCatalog.Areas, a => a.Scope == SettingsScope.Agent);
        Assert.All(AgentSettingsCatalog.Areas, a => Assert.Equal(SettingsScope.Agent, a.Scope));
        Assert.Contains("agent-settings", app);
        foreach (var key in new[] { "auto-archive", "archived-chats", "default-model", "compression-model", "delegation-model", "provider-keys" })
        {
            Assert.DoesNotContain(key, app);
            Assert.Contains(key, agent);
        }
        Assert.Equal(["Who it is", "How it thinks", "What it can use", "How it works on its own", "Project", "Advanced"], AgentSettingsCatalog.Areas.Select(a => a.Title));
    }

    [Theory]
    [InlineData("compression-threshold", "Compression Threshold")]
    [InlineData("no-such-row", "no-such-row")]
    public void Given_a_row_key_When_its_label_is_asked_Then_the_catalog_names_it_or_echoes_the_key(string key, string label)
    {
        // Given / When / Then
        Assert.Equal(label, SettingsCatalog.Label(key));
    }

    [Fact]
    public void Given_an_area_key_When_found_Then_the_area_comes_back_and_an_unknown_one_is_null()
    {
        // Given / When / Then
        Assert.Equal("Machines", SettingsCatalog.Find("machines")?.Title);
        Assert.Null(SettingsCatalog.Find("sessions"));
        Assert.Equal("Advanced", AgentSettingsCatalog.Find("advanced")?.Title);
        Assert.Null(AgentSettingsCatalog.Find("interface"));
        Assert.Equal("settings-panel-footer", SettingsCatalog.PanelId("footer"));
    }
}

public class SettingsSearchTests
{
    private static List<string> Rows(string query, IReadOnlyList<SettingsArea>? areas = null) =>
        [.. SettingsSearch.Filter(areas ?? AgentSettingsCatalog.Areas, query).SelectMany(s => s.Panels).SelectMany(p => p.Rows).Select(r => r.Key)];

    [Fact]
    public void Given_a_word_only_in_keywords_When_searched_Then_its_rows_show()
    {
        // Given / When
        var rows = Rows("compaction");

        // Then
        Assert.Equal(["compression-enabled", "compression-threshold", "compression-protect", "compression-model"], rows);
    }

    [Fact]
    public void Given_two_words_When_searched_Then_only_rows_holding_both_show()
    {
        // Given / When
        var rows = Rows("FOOTER cache", SettingsCatalog.Areas);

        // Then
        Assert.Equal(["footer-cache"], rows);
    }

    [Fact]
    public void Given_a_word_in_a_note_When_searched_Then_that_row_shows()
    {
        // Given / When
        var rows = Rows("pinned");

        // Then
        Assert.Equal(["auto-archive"], rows);
    }

    [Fact]
    public void Given_an_agent_setting_When_searched_in_the_app_settings_Then_the_pointer_to_the_agent_pages_shows()
    {
        // Given / When
        var rows = Rows("compression", SettingsCatalog.Areas);

        // Then
        Assert.Equal(["agent-settings"], rows);
    }

    [Fact]
    public void Given_an_area_title_When_searched_Then_every_row_of_that_area_shows_with_its_area()
    {
        // Given / When
        var sections = SettingsSearch.Filter(SettingsCatalog.Areas, "about");

        // Then
        Assert.Equal(["about"], sections.Select(s => s.Area.Key));
        Assert.Equal(3, SettingsSearch.Count(sections));
    }

    [Fact]
    public void Given_a_panel_title_When_searched_Then_its_rows_show()
    {
        // Given / When
        var rows = Rows("long chats");

        // Then
        Assert.Contains("compression-model", rows);
        Assert.DoesNotContain("default-model", rows);
    }

    [Fact]
    public void Given_nothing_matches_When_searched_Then_no_section_and_a_zero_count()
    {
        // Given / When
        var sections = SettingsSearch.Filter(SettingsCatalog.Areas, "zebra");

        // Then
        Assert.Empty(sections);
        Assert.Equal(0, SettingsSearch.Count(sections));
    }
}

public class SettingsPageStateTests
{
    [Fact]
    public void Given_a_new_page_When_shown_Then_the_first_area_is_whole()
    {
        // Given
        var page = new SettingsPageState();

        // When
        var sections = page.Sections();

        // Then
        Assert.Equal("interface", page.Area);
        Assert.Equal(SettingsCatalog.Areas[0].Panels.Count, Assert.Single(sections).Panels.Count);
    }

    [Fact]
    public void Given_an_agent_page_When_shown_and_searched_Then_only_its_own_areas_count()
    {
        // Given
        var page = new SettingsPageState(AgentSettingsCatalog.Areas);
        var changes = 0;
        page.Changed += () => changes++;

        // When
        var first = (page.Area, Assert.Single(page.Sections()).Area.Key);
        page.Show("interface");
        page.Show("advanced");
        page.Search("footer");
        var found = page.Sections();

        // Then
        Assert.Equal(("who", "who"), first);
        Assert.Equal("advanced", page.Area);
        Assert.Same(AgentSettingsCatalog.Areas, page.Areas);
        Assert.Empty(found);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void Given_a_search_When_an_area_is_picked_Then_the_search_ends_and_that_area_shows()
    {
        // Given
        var page = new SettingsPageState();
        page.Search("model");
        var changes = 0;
        page.Changed += () => changes++;

        // When
        page.Show("interface");

        // Then
        Assert.Equal(("interface", "", false, 1), (page.Area, page.Query, page.Searching, changes));
    }

    [Fact]
    public void Given_the_shown_area_When_picked_again_or_an_unknown_one_is_picked_Then_nothing_changes()
    {
        // Given
        var page = new SettingsPageState();
        var changes = 0;
        page.Changed += () => changes++;

        // When
        page.Show("interface");
        page.Show("nope");

        // Then
        Assert.Equal(("interface", 0), (page.Area, changes));
    }

    [Fact]
    public void Given_text_in_the_search_When_the_sections_are_drawn_Then_only_matches_show_and_blank_text_is_no_search()
    {
        // Given
        var page = new SettingsPageState(AgentSettingsCatalog.Areas);
        var changes = 0;
        page.Changed += () => changes++;

        // When
        page.Search("parallel");
        page.Search("parallel");
        var found = page.Sections();
        page.Search("   ");

        // Then
        Assert.Equal("delegation-parallel", Assert.Single(Assert.Single(Assert.Single(found).Panels).Rows).Key);
        Assert.False(page.Searching);
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task Given_a_write_When_it_succeeds_Then_the_row_says_saved_and_nothing_reverts()
    {
        // Given
        var page = new SettingsPageState();
        var reverted = false;
        RowState? during = null;

        // When
        var ok = await page.RunAsync("row", () => { during = page.StatusOf("row")?.State; return Task.CompletedTask; }, () => reverted = true);

        // Then
        Assert.True(ok);
        Assert.Equal(RowState.Saving, during);
        Assert.Equal(RowState.Saved, page.StatusOf("row")?.State);
        Assert.False(reverted);
    }

    [Fact]
    public async Task Given_a_write_When_the_gateway_refuses_it_Then_the_row_shows_why_and_the_control_reverts()
    {
        // Given
        var page = new SettingsPageState();
        var reverted = false;

        // When
        var ok = await page.RunAsync("row", () => throw new GatewayRpcException("PUT /api/config", 409, "config is managed"), () => reverted = true);

        // Then
        Assert.False(ok);
        Assert.True(reverted);
        Assert.Equal(new RowStatus(RowState.Failed, "Couldn't save: config is managed", 1), page.StatusOf("row"));
    }

    [Fact]
    public async Task Given_a_write_When_it_throws_a_bug_Then_it_propagates_and_nothing_reverts()
    {
        // Given
        var page = new SettingsPageState();
        var reverted = false;

        // When
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => page.RunAsync("row", () => throw new InvalidOperationException("bug"), () => reverted = true));

        // Then
        Assert.Equal("bug", thrown.Message);
        Assert.False(reverted);
    }

    [Fact]
    public async Task Given_two_writes_on_a_row_When_the_first_fails_after_the_second_started_Then_the_second_keeps_the_row()
    {
        // Given
        var page = new SettingsPageState();
        var first = new TaskCompletionSource();
        var second = new TaskCompletionSource();
        var a = page.RunAsync("row", () => first.Task);
        var b = page.RunAsync("row", () => second.Task);

        // When
        first.SetException(new HttpRequestException("down"));
        await a;
        var whileSecondRuns = page.StatusOf("row")?.State;
        second.SetResult();
        await b;

        // Then
        Assert.Equal(RowState.Saving, whileSecondRuns);
        Assert.Equal(RowState.Saved, page.StatusOf("row")?.State);
    }

    [Fact]
    public async Task Given_two_writes_on_a_row_When_the_first_succeeds_after_the_second_started_Then_the_second_keeps_the_row()
    {
        // Given
        var page = new SettingsPageState();
        var first = new TaskCompletionSource();
        var a = page.RunAsync("row", () => first.Task);
        var b = page.RunAsync("row", () => new TaskCompletionSource().Task);

        // When
        first.SetResult();
        await a;

        // Then
        Assert.Equal(RowState.Saving, page.StatusOf("row")?.State);
        Assert.False(b.IsCompleted);
    }

    [Fact]
    public async Task Given_a_saved_row_When_its_own_ticket_expires_Then_it_goes_quiet_and_an_older_ticket_does_nothing()
    {
        // Given
        var page = new SettingsPageState();
        await page.RunAsync("row", () => Task.CompletedTask);
        var old = page.StatusOf("row")!.Ticket;
        await page.RunAsync("row", () => Task.CompletedTask);
        var current = page.StatusOf("row")!.Ticket;

        // When
        page.Expire("row", old);
        var afterOld = page.StatusOf("row");
        page.Expire("row", current);

        // Then
        Assert.Equal(RowState.Saved, afterOld?.State);
        Assert.Null(page.StatusOf("row"));
    }

    [Fact]
    public async Task Given_a_failed_row_When_its_ticket_expires_Then_the_error_stays_until_dismissed()
    {
        // Given
        var page = new SettingsPageState();
        await page.RunAsync("row", () => throw new SettingInputException("Enter a number."));
        var changes = 0;
        page.Changed += () => changes++;

        // When
        page.Expire("row", page.StatusOf("row")!.Ticket);
        var kept = page.StatusOf("row");
        page.Dismiss("row");
        page.Dismiss("row");

        // Then
        Assert.Equal(new RowStatus(RowState.Failed, "Enter a number.", 1), kept);
        Assert.Null(page.StatusOf("row"));
        Assert.Equal(1, changes);
    }

    [Theory]
    [InlineData("timeout", "Couldn't save: the machine didn't answer in time.")]
    [InlineData("http", "Couldn't save: the machine can't be reached.")]
    [InlineData("gone", "Couldn't save: the machine can't be reached.")]
    [InlineData("connect", "Couldn't save: the machine can't be reached.")]
    public async Task Given_a_transport_failure_When_a_write_fails_Then_the_row_says_so_in_words(string kind, string reason)
    {
        // Given
        Exception error = kind switch
        {
            "timeout" => new TaskCanceledException(),
            "http" => new HttpRequestException("x"),
            "gone" => new GatewayDisconnectedException("x"),
            _ => new GatewayConnectException("x"),
        };
        var page = new SettingsPageState();

        // When
        await page.RunAsync("row", () => Task.FromException(error));

        // Then
        Assert.Equal(reason, page.StatusOf("row")?.Error);
    }
}

public class HermesSettingsTests
{
    [Fact]
    public void Given_an_empty_record_When_parsed_Then_hermes_defaults_hold()
    {
        // Given / When
        var s = HermesSettings.Parse(new JsonObject());

        // Then
        Assert.Equal(new HermesSettings(false, 3, null, true, 0.5, 20, null, null, 10, 0, ""), s);
    }

    [Fact]
    public void Given_a_full_record_When_parsed_Then_each_field_is_read()
    {
        // Given
        var config = JsonNode.Parse("""
            {"model":"gpt-x","sessions":{"auto_archive":true,"auto_archive_days":7},
             "compression":{"enabled":false,"threshold":0.85,"protect_last_n":30},
             "delegation":{"model":"small","provider":"openrouter","max_concurrent_children":4,"child_timeout_seconds":120,"reasoning_effort":" high ","base_url":" http://h/v1 "},
             "api_key":"never-read"}
            """);

        // When
        var s = HermesSettings.Parse(config);

        // Then
        Assert.Equal(new HermesSettings(true, 7, "gpt-x", false, 0.85, 30, "small", "openrouter", 4, 120, "high", "http://h/v1"), s);
    }

    [Theory]
    [InlineData("""{"model":{"default":"a","name":"b"}}""", "a")]
    [InlineData("""{"model":{"name":"b"}}""", "b")]
    [InlineData("""{"model":"  "}""", null)]
    [InlineData("""{"model":" gpt-x "}""", "gpt-x")]
    [InlineData("""{"model":7}""", null)]
    public void Given_a_model_in_any_shape_When_parsed_Then_its_name_is_read(string json, string? model)
    {
        // Given / When / Then
        Assert.Equal(model, HermesSettings.Parse(JsonNode.Parse(json)).Model);
    }

    [Theory]
    [InlineData("0", 3)]
    [InlineData("-2", 3)]
    [InlineData("\"7\"", 3)]
    [InlineData("2.5", 3)]
    [InlineData("1.4", 1)]
    [InlineData("14", 14)]
    public void Given_archive_days_When_parsed_Then_a_positive_number_rounds_and_anything_else_is_three(string days, int expected)
    {
        // Given / When / Then
        var json = "{\"sessions\":{\"auto_archive_days\":" + days + "}}";
        Assert.Equal(expected, HermesSettings.Parse(JsonNode.Parse(json)).AutoArchiveDays);
    }

    [Fact]
    public void Given_odd_values_When_parsed_Then_switches_keep_their_defaults_and_a_zero_threshold_is_the_default()
    {
        // Given
        var config = JsonNode.Parse("""{"sessions":{"auto_archive":"yes"},"compression":{"enabled":"no","threshold":0}}""");

        // When
        var s = HermesSettings.Parse(config);

        // Then
        Assert.Equal((false, true, 0.5), (s.AutoArchive, s.CompressionEnabled, s.CompressionThreshold));
    }

    [Fact]
    public void Given_no_record_When_parsed_Then_defaults_hold()
    {
        // Given / When / Then
        Assert.Equal(HermesSettings.Parse(new JsonObject()), HermesSettings.Parse(null));
    }

    [Fact]
    public void Given_hermes_empty_subagent_route_When_parsed_Then_it_reads_as_none()
    {
        // Given
        var config = JsonNode.Parse("""{"delegation":{"model":"","provider":" "}}""");

        // When
        var s = HermesSettings.Parse(config);

        // Then
        Assert.Equal(((string?)null, (string?)null), (s.DelegationModel, s.DelegationProvider));
    }
}

public class SettingValuesTests
{
    [Fact]
    public void Given_archive_days_When_the_choices_are_listed_Then_an_odd_value_joins_the_standard_ones_in_order()
    {
        // Given / When / Then
        Assert.Equal([1, 3, 7, 14, 30, 90], SettingValues.ArchiveChoices(3));
        Assert.Equal([1, 3, 5, 7, 14, 30, 90], SettingValues.ArchiveChoices(5));
        Assert.Equal(("After 1 day", "After 7 days"), (SettingValues.ArchiveLabel(1), SettingValues.ArchiveLabel(7)));
    }

    [Fact]
    public void Given_the_archive_state_When_shown_in_the_select_Then_off_is_never_and_on_is_its_days()
    {
        // Given
        var off = HermesSettings.Parse(JsonNode.Parse("""{"sessions":{"auto_archive_days":7}}"""));
        var on = off with { AutoArchive = true };

        // When / Then
        Assert.Equal(("off", "7"), (SettingValues.ArchiveValue(off), SettingValues.ArchiveValue(on)));
    }

    [Theory]
    [InlineData("off", """{"sessions":{"auto_archive":false,"auto_archive_days":7}}""")]
    [InlineData("14", """{"sessions":{"auto_archive":true,"auto_archive_days":14}}""")]
    [InlineData("0", null)]
    [InlineData("-3", null)]
    [InlineData("soon", null)]
    public void Given_an_archive_pick_When_patched_Then_both_keys_go_together(string choice, string? patch)
    {
        // Given / When / Then
        Assert.Equal(patch, SettingValues.ArchivePatch(choice, 7)?.ToJsonString());
    }

    [Theory]
    [InlineData("", "Inherit")]
    [InlineData("xhigh", "XHigh")]
    [InlineData("low", "Low")]
    public void Given_an_effort_When_labelled_Then_empty_inherits(string effort, string label)
    {
        // Given / When / Then
        Assert.Equal(label, SettingValues.EffortLabel(effort));
    }

    [Theory]
    [InlineData("85", 0.85)]
    [InlineData(" 50% ", 0.5)]
    [InlineData("1", 0.01)]
    [InlineData("100", 1.0)]
    [InlineData("75.5", 0.755)]
    public void Given_a_typed_percent_When_read_Then_the_ratio_is_stored(string text, double ratio)
    {
        // Given / When / Then
        Assert.Equal(ratio, SettingValues.Threshold(text), 6);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("0.5")]
    [InlineData("101")]
    [InlineData("lots")]
    public void Given_a_percent_out_of_range_When_read_Then_it_is_refused_with_what_fits(string text)
    {
        // Given / When
        var e = Assert.Throws<SettingInputException>(() => SettingValues.Threshold(text));

        // Then
        Assert.Equal("Enter a percent from 1 to 100.", e.Message);
    }

    [Theory]
    [InlineData(0.855, 86)]
    [InlineData(0.5, 50)]
    [InlineData(0.125, 13)]
    public void Given_a_ratio_When_shown_Then_it_is_a_whole_percent(double ratio, int percent)
    {
        // Given / When / Then
        Assert.Equal(percent, SettingValues.Percent(ratio));
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData(" 10 ", 10)]
    [InlineData("100", 100)]
    public void Given_a_whole_number_in_range_When_read_Then_it_is_kept(string text, int n)
    {
        // Given / When / Then
        Assert.Equal(n, SettingValues.Whole(text, 1, 100));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("101")]
    [InlineData("2.5")]
    [InlineData("")]
    public void Given_a_whole_number_out_of_range_When_read_Then_it_is_refused(string text)
    {
        // Given / When
        var e = Assert.Throws<SettingInputException>(() => SettingValues.Whole(text, 1, 100));

        // Then
        Assert.Equal("Enter a whole number from 1 to 100.", e.Message);
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("30", 30)]
    [InlineData("86400", 86400)]
    public void Given_a_subagent_timeout_When_read_Then_zero_or_thirty_and_up_is_kept(string text, int seconds)
    {
        // Given / When / Then
        Assert.Equal(seconds, SettingValues.ChildTimeout(text));
    }

    [Theory]
    [InlineData("29", "Enter 0 for no limit, or at least 30 seconds.")]
    [InlineData("1", "Enter 0 for no limit, or at least 30 seconds.")]
    [InlineData("86401", "Enter a whole number from 0 to 86400.")]
    [InlineData("-1", "Enter a whole number from 0 to 86400.")]
    public void Given_a_subagent_timeout_under_the_floor_When_read_Then_it_is_refused(string text, string message)
    {
        // Given / When / Then
        Assert.Equal(message, Assert.Throws<SettingInputException>(() => SettingValues.ChildTimeout(text)).Message);
    }

    [Theory]
    [InlineData("openrouter", "small", "openrouter|small")]
    [InlineData(" openrouter ", " small ", "openrouter|small")]
    [InlineData(null, "small", "|small")]
    [InlineData("openrouter", " ", "")]
    [InlineData(null, null, "")]
    public void Given_a_route_When_made_an_option_Then_provider_and_model_ride_together_and_no_model_is_inherit(string? provider, string? model, string value)
    {
        // Given / When / Then
        Assert.Equal(value, SettingValues.RouteValue(provider, model));
    }

    [Theory]
    [InlineData("", "", "")]
    [InlineData("openrouter|small", "openrouter", "small")]
    [InlineData("|small", "", "small")]
    [InlineData("a|b|c", "a", "b|c")]
    [InlineData(" p | m ", "p", "m")]
    public void Given_a_picked_option_When_read_Then_the_route_comes_back(string value, string provider, string model)
    {
        // Given / When / Then
        Assert.Equal((provider, model), SettingValues.ParseRoute(value));
    }

    [Theory]
    [InlineData("openrouter|")]
    [InlineData("nobar")]
    [InlineData(null)]
    public void Given_an_option_no_select_sends_When_read_Then_nothing_is_picked(string? value)
    {
        // Given / When / Then
        Assert.Null(SettingValues.ParseRoute(value));
    }

    [Theory]
    [InlineData(false, """{"delegation":{"model":"small","provider":"openrouter"}}""")]
    [InlineData(true, """{"delegation":{"model":"small","provider":"openrouter","base_url":"","api_key":"","api_mode":""}}""")]
    public void Given_a_subagent_route_When_patched_Then_model_and_provider_go_together_and_a_direct_endpoint_is_cleared(bool hadEndpoint, string patch)
    {
        // Given / When / Then
        Assert.Equal(patch, SettingValues.DelegationPatch("openrouter", "small", hadEndpoint).ToJsonString());
    }
}

public class ConfigPatchTests
{
    [Fact]
    public void Given_fields_under_one_block_When_patched_Then_they_share_it_and_others_nest_apart()
    {
        // Given / When
        var patch = ConfigPatch.Of(("sessions.auto_archive", true), ("sessions.auto_archive_days", 7), ("compression.threshold", 0.6), ("model", null));

        // Then
        Assert.Equal("""{"sessions":{"auto_archive":true,"auto_archive_days":7},"compression":{"threshold":0.6},"model":null}""", patch.ToJsonString());
    }
}

public class MachineStatusTests
{
    [Theory]
    [InlineData("Needs sign-in", GatewayState.Connected, false, "Needs sign-in", false)]
    [InlineData(null, null, false, "Not connected", false)]
    [InlineData(null, GatewayState.Connected, false, "Connected", true)]
    [InlineData(null, GatewayState.Failed, true, "Sign-in refused", false)]
    [InlineData(null, GatewayState.Failed, false, "Offline", false)]
    [InlineData(null, GatewayState.Connecting, false, "Connecting…", false)]
    [InlineData(null, GatewayState.Disconnected, false, "Connecting…", false)]
    public void Given_a_machine_When_its_line_is_made_Then_it_says_its_state(string? problem, GatewayState? state, bool authRejected, string text, bool online)
    {
        // Given / When / Then
        Assert.Equal((text, online), MachineStatus.Of(problem, state, authRejected));
    }

    [Theory]
    [InlineData("0.1.0-preview.3+abc123", "0.1.0-preview.3")]
    [InlineData(" 1.2.0 ", "1.2.0")]
    [InlineData(null, "unknown")]
    [InlineData("  ", "unknown")]
    public void Given_an_informational_version_When_cleaned_Then_build_metadata_goes(string? version, string clean)
    {
        // Given / When / Then
        Assert.Equal(clean, MachineStatus.CleanVersion(version));
    }
}

public class SettingsClientTests
{
    private sealed class Rest : IRestClient
    {
        public readonly List<(string Method, string Path, string? Body, string? Home)> Calls = [];
        public Func<string, string, JsonNode?> Answer = (_, _) => new JsonObject();

        public Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default)
        {
            Calls.Add(("GET", path, null, profileHome));
            return Task.FromResult(new RestResponse(Answer("GET", path), null, false));
        }

        public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default)
        {
            Calls.Add((method.Method, path, body?.ToJsonString(), profileHome));
            return Task.FromResult(Answer(method.Method, path));
        }

        public void Dispose() { }
    }

    private sealed class NoRpc : IGatewayRpc
    {
        public Task<JsonNode?> RequestAsync(string method, JsonObject? parameters = null, TimeSpan? timeout = null, CancellationToken ct = default) =>
            Task.FromResult<JsonNode?>(new JsonObject());
    }

    private const string Profiles = """{"profiles":[{"name":"default","path":"/h","is_default":true},{"name":"coder","path":"/h/profiles/coder","is_default":false}]}""";

    private static async Task<(AgentsClient Client, Rest Http)> MakeAsync(Func<string, JsonNode?>? answer = null)
    {
        var rest = new Rest();
        rest.Answer = (_, p) => p == "/api/profiles" ? JsonNode.Parse(Profiles) : answer?.Invoke(p) ?? new JsonObject();
        var client = new AgentsClient(rest, new NoRpc(), local: true);
        await client.ListAsync();
        return (client, rest);
    }

    [Fact]
    public async Task Given_a_patch_When_saved_Then_one_put_carries_it_on_the_agents_own_ticket()
    {
        // Given
        var (client, rest) = await MakeAsync();

        // When
        await client.PatchConfigAsync("coder", SettingValues.ArchivePatch("7", 3)!);

        // Then
        Assert.Equal(("PUT", "/api/config?profile=coder", """{"config":{"sessions":{"auto_archive":true,"auto_archive_days":7}}}""", "/h/profiles/coder"), rest.Calls[^1]);
    }

    [Fact]
    public async Task Given_an_agent_When_its_settings_are_read_Then_the_record_is_parsed_from_its_config()
    {
        // Given
        var (client, rest) = await MakeAsync(p => p.StartsWith("/api/config", StringComparison.Ordinal) ? JsonNode.Parse("""{"sessions":{"auto_archive":true}}""") : null);

        // When
        var s = (await client.GetConfigAsync("coder")).Hermes;

        // Then
        Assert.True(s.AutoArchive);
        Assert.Equal(("GET", "/api/config?profile=coder", "/h/profiles/coder"), (rest.Calls[^1].Method, rest.Calls[^1].Path, rest.Calls[^1].Home));
    }

    [Theory]
    [InlineData("""{"tasks":[{"task":"vision","provider":"x","model":"y"},{"task":"compression","provider":"openrouter","model":"small"}]}""", "small · openrouter")]
    [InlineData("""{"tasks":[{"task":"compression","provider":"auto","model":"small"}]}""", "Auto")]
    [InlineData("""{"tasks":[{"task":"compression","provider":"main","model":"small"}]}""", "Auto")]
    [InlineData("""{"tasks":[{"task":"compression","provider":"openrouter","model":" "}]}""", "Auto")]
    [InlineData("""{"tasks":[{"task":"compression","provider":"","model":"small"}]}""", "Auto")]
    [InlineData("""{"tasks":[]}""", "Auto")]
    [InlineData("""{}""", "Auto")]
    public async Task Given_the_auxiliary_routes_When_the_compression_model_is_asked_Then_an_unpinned_task_reads_auto(string body, string text)
    {
        // Given
        var (client, rest) = await MakeAsync(p => p.StartsWith("/api/model/auxiliary", StringComparison.Ordinal) ? JsonNode.Parse(body) : null);

        // When
        var model = await client.AuxiliaryModelAsync("coder", "compression");

        // Then
        Assert.Equal(text, model.Text);
        Assert.Equal(("/api/model/auxiliary?profile=coder", "/h/profiles/coder"), (rest.Calls[^1].Path, rest.Calls[^1].Home));
    }

    [Theory]
    [InlineData("""{"version":"1.0.4","release_date":"2026-01-01"}""", "1.0.4")]
    [InlineData("""{"gateway_running":true}""", null)]
    public async Task Given_a_machine_When_its_version_is_asked_Then_the_status_route_answers_without_a_profile(string body, string? version)
    {
        // Given
        var (client, rest) = await MakeAsync(p => p == "/api/status" ? JsonNode.Parse(body) : null);

        // When
        var answer = await client.VersionAsync();

        // Then
        Assert.Equal(version, answer);
        Assert.Equal(("GET", "/api/status", (string?)null), (rest.Calls[^1].Method, rest.Calls[^1].Path, rest.Calls[^1].Home));
    }
}
