using System.Text.Json.Nodes;
using Mercury.Core.Agents;
using Mercury.Core.Gateway;
using Mercury.Core.Shell;
using Mercury.Core.Tabs;

namespace Mercury.Tests;

public class AgentMenuTests
{
    private static AgentMenuContext Ctx(bool isDefault = false, bool isLocal = true, bool online = true, string? path = "/agents/coder",
        bool expanded = true, int others = 2, bool searching = false) =>
        new("Coder", "Gpubox", isDefault, isLocal, online, path, expanded, others, searching);

    private static AgentMenuItem Item(AgentMenuContext c, AgentMenuAction a) => AgentMenu.Items(c).Single(i => i.Action == a);

    [Fact]
    public void Given_a_local_online_agent_When_building_the_menu_Then_every_row_can_run_and_none_has_a_reason()
    {
        // Given
        var context = Ctx();

        // When
        var items = AgentMenu.Items(context);

        // Then
        Assert.Equal(11, items.Count);
        Assert.All(items, i => Assert.True(i.Enabled, i.Label));
        Assert.All(items, i => Assert.Null(i.Reason));
    }

    [Fact]
    public void Given_the_default_agent_When_building_the_menu_Then_only_delete_is_disabled_and_says_why()
    {
        // Given
        var context = Ctx(isDefault: true);

        // When
        var items = AgentMenu.Items(context);

        // Then
        var delete = Item(context, AgentMenuAction.Delete);
        Assert.False(delete.Enabled);
        Assert.Equal("The default agent can't be deleted.", delete.Reason);
        Assert.Equal([AgentMenuAction.Delete], items.Where(i => !i.Enabled).Select(i => i.Action));
    }

    [Fact]
    public void Given_a_remote_agent_When_building_the_menu_Then_copy_path_is_disabled_naming_the_machine()
    {
        // Given
        var context = Ctx(isLocal: false);

        // When
        var copy = Item(context, AgentMenuAction.CopyPath);

        // Then
        Assert.False(copy.Enabled);
        Assert.Contains("Gpubox", copy.Reason);
        Assert.Equal([AgentMenuAction.CopyPath], AgentMenu.Items(context).Where(i => !i.Enabled).Select(i => i.Action));
    }

    [Fact]
    public void Given_a_local_agent_without_a_known_folder_When_building_the_menu_Then_copy_path_is_disabled_with_its_own_reason()
    {
        // Given
        var context = Ctx(path: null);

        // When
        var copy = Item(context, AgentMenuAction.CopyPath);

        // Then
        Assert.False(copy.Enabled);
        Assert.Equal("The folder isn't known yet.", copy.Reason);
    }

    [Fact]
    public void Given_an_offline_machine_When_building_the_menu_Then_everything_that_calls_it_is_disabled_and_folding_and_copying_still_work()
    {
        // Given
        var context = Ctx(online: false);

        // When
        var items = AgentMenu.Items(context);

        // Then
        AgentMenuAction[] needsMachine =
        [
            AgentMenuAction.NewChat, AgentMenuAction.OpenSettings, AgentMenuAction.EditInstructions, AgentMenuAction.ModelAndReasoning,
            AgentMenuAction.Rename, AgentMenuAction.Color, AgentMenuAction.Duplicate, AgentMenuAction.Delete,
        ];
        Assert.Equal(needsMachine.Order(), items.Where(i => !i.Enabled).Select(i => i.Action).Order());
        Assert.All(items.Where(i => !i.Enabled), i => Assert.Equal("Gpubox is offline. This works again once it reconnects.", i.Reason));
    }

    [Fact]
    public void Given_the_default_agent_on_an_offline_machine_When_building_the_menu_Then_delete_names_the_default_rule_first()
    {
        // Given
        var context = Ctx(isDefault: true, online: false);

        // When
        var delete = Item(context, AgentMenuAction.Delete);

        // Then
        Assert.Equal("The default agent can't be deleted.", delete.Reason);
    }

    [Theory]
    [InlineData(true, "Collapse chats")]
    [InlineData(false, "Expand chats")]
    public void Given_a_card_state_When_building_the_menu_Then_the_fold_row_names_the_move_it_makes(bool expanded, string label)
    {
        // Given
        var context = Ctx(expanded: expanded);

        // When
        var fold = Item(context, AgentMenuAction.ToggleChats);

        // Then
        Assert.Equal(label, fold.Label);
        Assert.True(fold.Enabled);
    }

    [Fact]
    public void Given_no_other_agent_open_When_building_the_menu_Then_collapse_others_is_disabled_and_says_so()
    {
        // Given
        var context = Ctx(others: 0);

        // When
        var item = Item(context, AgentMenuAction.CollapseOthers);

        // Then
        Assert.False(item.Enabled);
        Assert.Equal("The other agents are already collapsed.", item.Reason);
        Assert.True(Item(context, AgentMenuAction.ToggleChats).Enabled);
    }

    [Fact]
    public void Given_a_search_is_open_When_building_the_menu_Then_both_fold_rows_are_disabled_with_the_search_reason()
    {
        // Given
        var context = Ctx(searching: true);

        // When
        var fold = Item(context, AgentMenuAction.ToggleChats);
        var others = Item(context, AgentMenuAction.CollapseOthers);

        // Then
        Assert.False(fold.Enabled);
        Assert.False(others.Enabled);
        Assert.Contains("search", fold.Reason);
        Assert.Equal(fold.Reason, others.Reason);
    }

    [Fact]
    public void Given_the_menu_When_listing_rows_Then_only_delete_is_danger_and_it_is_last_in_its_own_group()
    {
        // Given
        var items = AgentMenu.Items(Ctx());

        // When
        var danger = items.Where(i => i.Danger).ToList();

        // Then
        Assert.Equal([AgentMenuAction.Delete], danger.Select(i => i.Action));
        Assert.Equal(items[^1], danger[0]);
        Assert.DoesNotContain(items.Where(i => !i.Danger), i => i.Group == danger[0].Group);
    }

    [Theory]
    [InlineData("coder", false, null)]
    [InlineData("  coder-2  ", false, null)]
    [InlineData("", false, "Name is required.")]
    [InlineData("Coder", false, "Invalid name.")]
    [InlineData("-x", false, "Invalid name.")]
    [InlineData("root", false, "reserved")]
    [InlineData("taken", false, "already exists on Gpubox")]
    [InlineData("Any Display Name", true, null)]
    [InlineData("   ", true, "Name is required.")]
    [InlineData("taken", true, null)]
    public void Given_a_typed_name_When_checking_a_rename_Then_the_problem_matches_the_agent_pages_rules(string typed, bool isDefault, string? problem)
    {
        // Given
        string[] existing = ["taken", "other"];

        // When
        var result = AgentMenu.RenameProblem(typed, isDefault, "Gpubox", existing);

        // Then
        if (problem is null) Assert.Null(result);
        else Assert.Contains(problem, result);
    }

    [Fact]
    public void Given_an_agent_and_machine_When_warning_before_a_delete_Then_it_names_both_and_what_hermes_removes()
    {
        // Given / When
        var text = AgentDeletion.Warning("Coder", "Gpubox");

        // Then
        Assert.Contains("“Coder”", text);
        Assert.Contains("Gpubox", text);
        Assert.Contains("on this device:", AgentDeletion.Warning("Coder", "This device", local: true));
        Assert.DoesNotContain("This device", AgentDeletion.Warning("Coder", "This device", local: true));
        foreach (var removed in new[] { "folder", "settings", "API keys", "memory", "chats", "skills", "routines", "can't be undone" })
            Assert.Contains(removed, text);
    }

    // ---- the delete flow

    private sealed class Rest : IRestClient
    {
        public readonly List<(string Method, string Path)> Calls = [];
        public readonly List<string> Order = [];
        public Func<Task<JsonNode?>> Answer = () => Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });

        public Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default)
        {
            Order.Add("GET " + path);
            return Task.FromResult(new RestResponse(new JsonObject(), null, false));
        }

        public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default)
        {
            Calls.Add((method.Method, path));
            Order.Add(method.Method + " " + path);
            return Answer();
        }

        public void Dispose() { }
    }

    private sealed class NoRpc : IGatewayRpc
    {
        public Task<JsonNode?> RequestAsync(string method, JsonObject? parameters = null, TimeSpan? timeout = null, CancellationToken ct = default) => Task.FromResult<JsonNode?>(null);
    }

    private static (AgentsClient Client, Rest Http) Client() { var rest = new Rest(); return (new AgentsClient(rest, new NoRpc(), local: false), rest); }

    private static SessionRef Coder(string id, string gateway = "box") => new("coder", id, gateway);

    private static TabStore Tabs()
    {
        var tabs = new TabStore();
        tabs.OpenSession(Coder("c1"), "c1");
        tabs.OpenSession(new SessionRef("coder", "same-name-elsewhere", "other"), "elsewhere");
        tabs.OpenSession(new SessionRef("writer", "w1", "box"), "w1");
        tabs.NewChat("coder", gateway: "box");
        return tabs;
    }

    [Fact]
    public async Task Given_open_tabs_of_the_agent_When_it_is_deleted_Then_its_tabs_close_and_other_agents_and_machines_keep_theirs()
    {
        // Given
        var (client, http) = Client();
        var tabs = Tabs();
        var refreshed = 0;

        // When
        await AgentDeletion.RunAsync(client, tabs, new AgentsPageState(), "box", "coder", () => { refreshed++; return Task.CompletedTask; });

        // Then
        Assert.Equal([("DELETE", "/api/profiles/coder")], http.Calls);
        Assert.Equal(["GET /api/profiles", "DELETE /api/profiles/coder"], http.Order);
        Assert.Equal(["elsewhere", "w1"], tabs.Tabs.Select(t => t.Title));
        Assert.Equal(1, refreshed);
    }

    [Fact]
    public async Task Given_the_agent_had_tabs_When_it_is_deleted_Then_none_of_them_can_be_reopened()
    {
        // Given
        var (client, _) = Client();
        var tabs = Tabs();
        tabs.Close(tabs.FindBySession(Coder("c1"))!.Id);

        // When
        await AgentDeletion.RunAsync(client, tabs, new AgentsPageState(), "box", "coder", () => Task.CompletedTask);

        // Then
        var reopened = new List<ChatTab>();
        while (tabs.ReopenClosed() is { } tab) reopened.Add(tab);
        Assert.DoesNotContain(reopened, t => t.Profile == "coder" && t.Gateway == "box");
        Assert.DoesNotContain(tabs.Tabs, t => t.Profile == "coder" && t.Gateway == "box");
    }

    [Fact]
    public async Task Given_the_active_tab_belongs_to_the_agent_When_it_is_deleted_Then_another_tab_becomes_active()
    {
        // Given
        var (client, _) = Client();
        var tabs = Tabs();
        tabs.Activate(tabs.FindBySession(Coder("c1"))!.Id);

        // When
        await AgentDeletion.RunAsync(client, tabs, new AgentsPageState(), "box", "coder", () => Task.CompletedTask);

        // Then
        Assert.NotNull(tabs.Active);
        Assert.False(tabs.Active!.Profile == "coder" && tabs.Active.Gateway == "box");
    }

    [Fact]
    public async Task Given_the_agent_page_shows_the_agent_When_it_is_deleted_Then_the_page_goes_back_to_the_directory()
    {
        // Given
        var (client, _) = Client();
        var page = new AgentsPageState();
        page.Go(AgentsView.Of("box", "coder"));

        // When
        await AgentDeletion.RunAsync(client, new TabStore(), page, "box", "coder", () => Task.CompletedTask);

        // Then
        Assert.True(page.View.IsDirectory);
    }

    [Fact]
    public async Task Given_the_agent_page_shows_another_agent_When_one_is_deleted_Then_the_page_stays()
    {
        // Given
        var (client, _) = Client();
        var page = new AgentsPageState();
        page.Go(AgentsView.Of("box", "writer"));

        // When
        await AgentDeletion.RunAsync(client, new TabStore(), page, "box", "coder", () => Task.CompletedTask);

        // Then
        Assert.Equal(AgentsView.Of("box", "writer"), page.View);
    }

    [Fact]
    public async Task Given_the_gateway_refuses_the_delete_When_running_it_Then_the_error_surfaces_and_nothing_closes_or_refreshes()
    {
        // Given
        var (client, http) = Client();
        http.Answer = () => throw new HttpRequestException("refused");
        var tabs = Tabs();
        var page = new AgentsPageState();
        page.Go(AgentsView.Of("box", "coder"));
        var refreshed = false;

        // When
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
            AgentDeletion.RunAsync(client, tabs, page, "box", "coder", () => { refreshed = true; return Task.CompletedTask; }));

        // Then
        Assert.Equal("refused", failure.Message);
        Assert.Equal(4, tabs.Tabs.Count);
        Assert.Equal(AgentsView.Of("box", "coder"), page.View);
        Assert.False(refreshed);
    }

    [Fact]
    public async Task Given_the_default_agent_When_deleting_Then_it_is_refused_before_any_call_and_its_tabs_stay()
    {
        // Given
        var (client, http) = Client();
        var tabs = new TabStore();
        tabs.NewChat("default", gateway: "box");

        // When
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AgentDeletion.RunAsync(client, tabs, new AgentsPageState(), "box", "default", () => Task.CompletedTask));

        // Then
        Assert.Empty(http.Calls);
        Assert.Single(tabs.Tabs);
    }

    [Fact]
    public async Task Given_an_agent_with_tabs_When_renamed_Then_the_gateway_is_asked_and_tabs_and_page_follow()
    {
        // Given
        var (client, http) = Client();
        var tabs = Tabs();
        var page = new AgentsPageState();
        page.Go(AgentsView.Of("box", "coder"));

        // When
        var changed = await AgentRenaming.RunAsync(client, tabs, page, "box", "coder", "builder", isDefault: false);

        // Then
        Assert.Contains(("PATCH", "/api/profiles/coder"), http.Calls);
        Assert.Equal(["GET /api/profiles", "PATCH /api/profiles/coder"], http.Order);
        Assert.Equal(2, changed.Count);
        Assert.Contains(tabs.Tabs, t => t.Profile == "builder");
        Assert.Equal(AgentsView.Of("box", "builder"), page.View);
    }

    [Fact]
    public async Task Given_the_default_agent_When_renamed_Then_only_the_display_name_is_sent_and_tabs_and_page_stay()
    {
        // Given
        var (client, http) = Client();
        var tabs = new TabStore();
        tabs.NewChat("default", gateway: "box");
        var page = new AgentsPageState();
        page.Go(AgentsView.Of("box", "default"));

        // When
        var changed = await AgentRenaming.RunAsync(client, tabs, page, "box", "default", "Hermes Prime", isDefault: true);

        // Then
        Assert.Contains(("PATCH", "/api/profiles/default"), http.Calls);
        Assert.Empty(changed);
        Assert.Equal("default", tabs.Tabs[0].Profile);
        Assert.Equal(AgentsView.Of("box", "default"), page.View);
    }

    [Fact]
    public async Task Given_the_gateway_refuses_a_rename_When_running_it_Then_tabs_and_page_stay()
    {
        // Given
        var (client, http) = Client();
        http.Answer = () => throw new HttpRequestException("refused");
        var tabs = Tabs();
        var page = new AgentsPageState();
        page.Go(AgentsView.Of("box", "coder"));

        // When
        await Assert.ThrowsAsync<HttpRequestException>(() => AgentRenaming.RunAsync(client, tabs, page, "box", "coder", "builder", false));

        // Then
        Assert.DoesNotContain(tabs.Tabs, t => t.Profile == "builder");
        Assert.Equal(AgentsView.Of("box", "coder"), page.View);
    }

    // ---- tabs

    [Fact]
    public void Given_no_tab_of_the_agent_When_closing_its_tabs_Then_nothing_changes_and_no_change_is_announced()
    {
        // Given
        var tabs = Tabs();
        var changes = 0;
        tabs.Changed += () => changes++;

        // When
        var closed = tabs.CloseAgent("box", "nobody");

        // Then
        Assert.Equal(0, closed);
        Assert.Equal(4, tabs.Tabs.Count);
        Assert.Equal(0, changes);
    }

    [Fact]
    public void Given_a_tab_whose_session_is_the_agents_but_whose_profile_field_differs_When_closing_Then_it_closes_too()
    {
        // Given
        var tabs = new TabStore();
        tabs.Restore(new TabSnapshot([
            new ChatTab(Guid.NewGuid(), "coder", Coder("c1"), "c1", "", "box"),
            new ChatTab(Guid.NewGuid(), "writer", Coder("c2"), "c2", "", "box"),
        ], null));

        // When
        var closed = tabs.CloseAgent("box", "coder");

        // Then
        Assert.Equal(2, closed);
        Assert.Empty(tabs.Tabs);
        Assert.Null(tabs.ActiveId);
    }

    [Fact]
    public void Given_tabs_of_an_agent_When_it_is_renamed_Then_its_tabs_and_their_sessions_follow_and_others_stay()
    {
        // Given
        var tabs = Tabs();
        var active = tabs.ActiveId;

        // When
        var changed = tabs.RenameAgent("box", "coder", "builder");

        // Then
        Assert.Equal(2, changed.Count);
        Assert.Equal(["builder", "coder", "writer", "builder"], tabs.Tabs.Select(t => t.Profile));
        Assert.Equal(new SessionRef("builder", "c1", "box"), tabs.Tabs[0].Session);
        Assert.Equal(new SessionRef("coder", "same-name-elsewhere", "other"), tabs.Tabs[1].Session);
        Assert.Equal(active, tabs.ActiveId);
    }

    [Fact]
    public void Given_no_tab_of_the_agent_When_renaming_Then_nothing_is_announced()
    {
        // Given
        var tabs = Tabs();
        var changes = 0;
        tabs.Changed += () => changes++;

        // When
        var changed = tabs.RenameAgent("box", "nobody", "somebody");

        // Then
        Assert.Empty(changed);
        Assert.Equal(0, changes);
    }

    // ---- folding

    [Fact]
    public void Given_open_and_unset_cards_When_collapsing_some_Then_those_are_closed_and_the_rest_keep_their_state()
    {
        // Given
        var layout = new ShellLayout { ProfileExpansion = System.Collections.Immutable.ImmutableDictionary<string, bool>.Empty.Add("a", true).Add("b", true).Add("keep", true) };

        // When
        var next = layout.WithAgentsCollapsed(["a", "b", "never-set"]);

        // Then
        Assert.False(next.ProfileExpansion["a"]);
        Assert.False(next.ProfileExpansion["b"]);
        Assert.False(next.ProfileExpansion["never-set"]);
        Assert.True(next.ProfileExpansion["keep"]);
        Assert.True(layout.ProfileExpansion["a"]);
    }

    // ---- jumping to the agent page

    [Fact]
    public void Given_a_jump_to_an_area_When_the_page_takes_it_Then_it_gets_the_area_and_panel_once()
    {
        // Given
        var page = new AgentsPageState();

        // When
        var moved = page.OpenAgent("box", "coder", "who", "instructions");
        var first = page.TakePendingArea();
        var second = page.TakePendingArea();

        // Then
        Assert.True(moved);
        Assert.Equal(AgentsView.Of("box", "coder"), page.View);
        Assert.Equal(("who", "instructions"), first);
        Assert.Null(second);
    }

    [Fact]
    public void Given_a_plain_open_after_a_jump_When_the_page_takes_it_Then_no_stale_area_is_left()
    {
        // Given
        var page = new AgentsPageState();
        page.OpenAgent("box", "coder", "thinks", "main-model");

        // When
        page.OpenAgent("box", "writer");

        // Then
        Assert.Null(page.TakePendingArea());
    }

    [Fact]
    public void Given_unsaved_instructions_When_jumping_to_another_agent_Then_the_move_is_held_and_reported()
    {
        // Given
        var page = new AgentsPageState();
        page.Loaded("saved");
        page.Edit("changed");

        // When
        var moved = page.OpenAgent("box", "coder", "who");

        // Then
        Assert.False(moved);
        Assert.Equal(AgentsView.Of("box", "coder"), page.Held);
    }

    [Fact]
    public void Given_a_duplicate_request_When_the_page_takes_it_Then_it_gets_the_source_once_and_shows_the_directory()
    {
        // Given
        var page = new AgentsPageState();
        page.Go(AgentsView.Of("box", "coder"));

        // When
        page.RequestCreate("box", "coder");
        var first = page.TakePendingCreate();
        var second = page.TakePendingCreate();

        // Then
        Assert.Equal(("box", (string?)"coder"), first);
        Assert.Null(second);
        Assert.True(page.View.IsDirectory);
    }

    [Fact]
    public void Given_a_new_agent_request_from_a_machine_When_the_page_takes_it_Then_it_gets_that_machine_with_no_source()
    {
        // Given
        var page = new AgentsPageState();
        page.Go(AgentsView.Of("box", "coder"));

        // When
        page.RequestCreate("studio");
        var pending = page.TakePendingCreate();

        // Then
        Assert.Equal(("studio", (string?)null), pending);
        Assert.True(page.View.IsDirectory);
    }

    [Fact]
    public void Given_unsaved_instructions_When_a_new_agent_is_requested_Then_the_move_is_held_and_the_request_waits()
    {
        // Given
        var page = new AgentsPageState();
        page.Go(AgentsView.Of("box", "coder"));
        page.Loaded("saved");
        page.Edit("draft");

        // When
        page.RequestCreate("studio");

        // Then
        Assert.NotNull(page.Held);
        Assert.Equal(("studio", (string?)null), page.PendingCreate);
    }

    [Fact]
    public void Given_the_page_shows_a_deleted_agent_with_unsaved_instructions_When_it_is_gone_Then_the_page_leaves_without_a_prompt()
    {
        // Given
        var page = new AgentsPageState();
        page.Go(AgentsView.Of("box", "coder"));
        page.Loaded("saved");
        page.Edit("changed");

        // When
        page.AgentGone("box", "coder");

        // Then
        Assert.True(page.View.IsDirectory);
        Assert.False(page.Dirty);
        Assert.Null(page.Held);
    }

    [Fact]
    public void Given_the_page_shows_an_agent_When_it_is_renamed_Then_the_page_follows_and_a_different_agent_does_not_move_it()
    {
        // Given
        var page = new AgentsPageState();
        page.Go(AgentsView.Of("box", "coder"));

        // When
        page.AgentRenamed("other", "coder", "x");
        var untouched = page.View;
        page.AgentRenamed("box", "coder", "builder");

        // Then
        Assert.Equal(AgentsView.Of("box", "coder"), untouched);
        Assert.Equal(AgentsView.Of("box", "builder"), page.View);
    }
}
