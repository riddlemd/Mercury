using System.Text.Json.Nodes;
using Mercury.Core.Agents;
using Mercury.Core.Gateway;
using Mercury.Core.Groups;
using Mercury.Core.Groups.Store;

namespace Mercury.Tests;

public class GroupMembershipTests
{
    [Fact]
    public void Given_typed_text_When_slugged_Then_it_is_a_lowercase_name_with_no_dangling_dashes()
    {
        Assert.Equal("riftway-crew", GroupMembership.Slug("Riftway Crew!"));
    }

    [Fact]
    public void Given_a_group_and_a_machine_When_named_Then_the_default_is_group_dash_machine()
    {
        Assert.Equal("riftway-studio-mac", GroupMembership.DefaultName("Riftway", "Studio Mac"));
    }

    [Fact]
    public void Given_very_long_names_When_named_Then_the_default_fits_a_profile_name_and_ends_clean()
    {
        // When
        var name = GroupMembership.DefaultName(new string('a', 50), new string('b', 50) + "-");

        // Then
        Assert.Null(AgentNames.Problem(name));
        Assert.Equal(64, name.Length);
    }

    [Fact]
    public void Given_a_group_name_that_slugs_to_nothing_When_named_Then_the_default_is_just_the_machine()
    {
        Assert.Equal("desk", GroupMembership.DefaultName("!!!", "Desk"));
    }

    [Fact]
    public void Given_a_name_cut_at_a_dash_When_named_Then_the_dangling_dash_is_dropped()
    {
        // When
        var name = GroupMembership.DefaultName(new string('a', 63), "b");

        // Then
        Assert.Equal(new string('a', 63), name);
    }

    [Fact]
    public void Given_a_machine_name_with_a_domain_When_named_Then_only_the_short_name_is_used()
    {
        Assert.Equal("studio-laptop", GroupMembership.DefaultName("studio", GroupMembership.ShortHost("Laptop.local")));
    }

    [Fact]
    public void Given_an_invalid_name_When_checked_Then_the_agents_page_wording_is_returned()
    {
        Assert.Equal(AgentNames.Problem("Bad Name"), GroupMembership.NameProblem("Bad Name", [], "Desk"));
        Assert.Equal(AgentNames.Problem(""), GroupMembership.NameProblem("", [], "Desk"));
    }

    [Fact]
    public void Given_a_name_an_agent_already_has_When_checked_Then_it_says_so_naming_the_machine()
    {
        // When
        var problem = GroupMembership.NameProblem("studio-desk", ["default", "Studio-Desk"], "Desk");

        // Then
        Assert.Equal("An agent named “studio-desk” already exists on Desk.", problem);
    }

    [Fact]
    public void Given_a_free_valid_name_When_checked_Then_there_is_no_problem()
    {
        Assert.Null(GroupMembership.NameProblem("studio-desk", ["default"], "Desk"));
    }

    [Fact]
    public void Given_a_member_on_the_same_machine_When_choosing_a_source_Then_its_profile_is_cloned()
    {
        // When
        var source = GroupMembership.CloneSource([("tower", "far"), ("desk", null), ("desk", "near"), ("desk", "second")], "desk", ["default", "near"]);

        // Then
        Assert.Equal("near", source);
    }

    [Fact]
    public void Given_no_member_on_the_machine_When_choosing_a_source_Then_it_is_default()
    {
        Assert.Equal("default", GroupMembership.CloneSource([("tower", "far")], "desk", ["default", "far"]));
    }

    [Fact]
    public void Given_a_member_whose_agent_the_machine_no_longer_has_When_choosing_a_source_Then_it_falls_back_to_default()
    {
        Assert.Equal("default", GroupMembership.CloneSource([("desk", "gone")], "desk", ["default"]));
    }

    [Fact]
    public void Given_a_member_whose_profile_differs_in_case_When_choosing_a_source_Then_the_machines_own_spelling_is_used()
    {
        Assert.Equal("near", GroupMembership.CloneSource([("desk", "NEAR")], "desk", ["default", "near"]));
    }

    [Fact]
    public void Given_a_machine_without_a_default_agent_When_choosing_a_source_Then_it_is_blank()
    {
        Assert.Equal("", GroupMembership.CloneSource([], "desk", ["other"]));
    }

    [Fact]
    public void Given_a_body_with_a_board_When_the_rules_are_taken_Then_they_stop_before_the_board()
    {
        // When
        var rules = GroupMembership.Rules("# Rules\n\nBe kind.\n\n## Board\n### A\n- Now: x\n\n## Hand-offs\n");

        // Then
        Assert.Equal("# Rules\n\nBe kind.", rules);
    }

    [Fact]
    public void Given_a_body_without_a_board_When_the_rules_are_taken_Then_all_of_it_is_the_rules()
    {
        Assert.Equal("Be kind.", GroupMembership.Rules("\nBe kind.\n\n"));
    }

    [Fact]
    public void Given_a_body_with_crlf_When_the_rules_are_taken_Then_lines_are_joined_with_plain_newlines()
    {
        Assert.Equal("one\ntwo", GroupMembership.Rules("one\r\ntwo\r\n## Board\r\n"));
        Assert.Equal("one\ntwo", GroupMembership.Rules("one\r\ntwo\r\n"));
    }

    [Fact]
    public void Given_a_body_with_crlf_and_a_lowercase_board_heading_When_the_rules_are_taken_Then_they_stop_before_it()
    {
        Assert.Equal("Be kind.", GroupMembership.Rules("Be kind.\r\n\r\n## board\r\n### A\r\n"));
    }

    [Fact]
    public void Given_a_board_heading_inside_a_code_fence_When_the_rules_are_taken_Then_it_does_not_cut_them()
    {
        // When
        var rules = GroupMembership.Rules("Example:\n```\n## Board\n```\nMore.\n## Board\n### A\n");

        // Then
        Assert.Equal("Example:\n```\n## Board\n```\nMore.", rules);
    }

    [Fact]
    public void Given_a_group_When_its_markers_are_made_Then_they_name_the_groups_slug()
    {
        Assert.Equal(("<!-- collab-group:riftway -->", "<!-- /collab-group:riftway -->"), (GroupMembership.OpenMarker("Riftway"), GroupMembership.CloseMarker("Riftway")));
    }

    [Fact]
    public void Given_a_group_When_the_new_agents_instructions_are_made_Then_they_are_the_identity_line_without_a_rules_block()
    {
        // When
        var soul = GroupMembership.Soul("Riftway Crew", "Desk");

        // Then
        Assert.Equal("You are a member of the “Riftway Crew” collaboration group, working on Desk.\n", soul);
    }

    [Fact]
    public void Given_instructions_with_the_marker_When_checked_Then_the_block_is_there_only_for_that_group()
    {
        // Given
        var soul = "Hi.\n<!-- collab-group:riftway -->\nx\n<!-- /collab-group:riftway -->";

        // Then
        Assert.True(GroupMembership.HasBlock(soul, "riftway"));
        Assert.False(GroupMembership.HasBlock(soul, "studio"));
    }

    [Fact]
    public void Given_padding_around_the_machine_When_the_reach_is_made_Then_it_is_trimmed()
    {
        Assert.Equal("desk/p", GroupMembership.Reach("  Desk ", "p"));
    }

    [Fact]
    public void Given_a_machine_and_a_profile_When_the_reach_is_made_Then_the_machine_is_lowercase()
    {
        Assert.Equal("back office/studio-desk", GroupMembership.Reach("Back Office", "studio-desk"));
    }
}

public class MemberAdditionTests
{
    private const string Group = "---\ngroup: Studio\nmembers:\n  - profile: scribe\n    machine: Laptop\n    tags: [macOS]\n    reach: laptop/scribe\n---\n\n## Board\n### laptop/scribe\n- Now: x\n";

    /// <summary>A group's text held in memory, as the store hands it to an addition (nothing on disk).</summary>
    private sealed class MemoryText(string text) : IGroupText
    {
        public string Text { get; private set; } = text;

        public bool Gone { get; set; }

        public Task<string> ReadAsync(CancellationToken ct = default) =>
            Gone ? Task.FromException<string>(new MachineFilesException("this group is no longer in the store")) : Task.FromResult(Text);

        public Task<string?> EditAsync(Func<string, string> edit, string action, string detail, CancellationToken ct = default)
        {
            if (Gone) return Task.FromResult<string?>("This group is no longer in the store.");
            try { Text = edit(Text); return Task.FromResult<string?>(null); }
            catch (GroupEditException e) { return Task.FromResult<string?>(e.Message); }
        }
    }

    private readonly MemoryText _text = new(Group);

    private sealed class Rest : IRestClient
    {
        public readonly List<(string Method, string Path, JsonNode? Body)> Calls = [];
        public readonly Dictionary<string, JsonNode?> Gets = [];
        public Func<HttpMethod, string, CancellationToken, Task<JsonNode?>> Answer = (_, _, _) => Task.FromResult<JsonNode?>(new JsonObject { ["path"] = "/h/x", ["soul_set"] = true });

        public Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default)
        {
            Calls.Add(("GET", path, null));
            return Task.FromResult(new RestResponse(Gets.GetValueOrDefault(path) ?? new JsonObject(), null, false));
        }

        public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default)
        {
            Calls.Add((method.Method, path, body?.DeepClone()));
            return Answer(method, path, ct);
        }

        public void Dispose() { }
    }

    private sealed class NoRpc : IGatewayRpc
    {
        public Task<JsonNode?> RequestAsync(string method, JsonObject? parameters = null, TimeSpan? timeout = null, CancellationToken ct = default) => Task.FromResult<JsonNode?>(null);
    }

    private (AgentsClient Client, Rest Http) Make() { var rest = new Rest(); return (new AgentsClient(rest, new NoRpc(), local: false), rest); }

    private AddMemberRequest NewAgent(string profile = "studio-desk") =>
        new("studio", "Studio", "tower", "Tower", "Desk", profile, ["Windows"], CreateNew: true, "default", "Main agent", "Be kind.");

    private AddMemberRequest Existing(string profile = "helper") =>
        new("studio", "Studio", "tower", "Tower", "Desk", profile, ["Windows"], CreateNew: false, null, null, null);

    private static string Fields(GroupMember m) => $"{m.Profile}|{m.Machine}|{string.Join(',', m.Tags)}|{m.Reach}";

    private IReadOnlyList<GroupMember> Members() => GroupFileParser.Parse(_text.Text, "studio.md").Group!.Members;

    [Fact]
    public void Given_a_request_When_its_member_is_read_Then_it_carries_profile_machine_tags_and_reach_and_no_display_name()
    {
        // When
        var member = NewAgent().Member;

        // Then
        Assert.Equal("studio-desk|Desk|windows|desk/studio-desk", Fields(member));
    }

    [Fact]
    public void Given_a_new_agent_request_When_previewed_Then_it_shows_the_create_call_and_the_member()
    {
        // When
        var preview = NewAgent().Preview();

        // Then
        Assert.Equal(("studio-desk", "default", "Be kind."), (preview["create"]!["name"]!.GetValue<string>(), preview["create"]!["clone_from"]!.GetValue<string>(), preview["create"]!["soul"]!.GetValue<string>()));
        Assert.Equal("desk/studio-desk", preview["member"]!["reach"]!.GetValue<string>());
        Assert.Equal("Tower", preview["machine"]!.GetValue<string>());
    }

    [Fact]
    public void Given_an_existing_agent_request_When_previewed_Then_there_is_no_create_and_no_instructions_edit()
    {
        // When
        var preview = Existing().Preview();

        // Then
        Assert.Null(preview["create"]);
        Assert.False(preview.ContainsKey("addRulesToInstructions"));
        Assert.True(preview["rulesFile"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Given_a_new_agent_When_run_Then_it_is_created_then_the_list_refreshed_then_the_file_gets_the_member_and_a_board_heading()
    {
        // Given
        var (client, rest) = Make();
        var order = new List<string>();
        var addition = new MemberAddition(NewAgent(), client, () => { order.Add($"refresh after {rest.Calls.Count} calls, members {Members().Count}"); return Task.CompletedTask; }, _text);
        var steps = new List<string>();
        addition.Changed += () => steps.Add(addition.Step);

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal(CreationState.Done, addition.State);
        Assert.Equal(["refresh after 1 calls, members 1"], order);
        var call = Assert.Single(rest.Calls);
        Assert.Equal(("POST", "/api/profiles"), (call.Method, call.Path));
        Assert.Equal(("studio-desk", "default", "Be kind."), (call.Body!["name"]!.GetValue<string>(), call.Body["clone_from"]!.GetValue<string>(), call.Body["soul"]!.GetValue<string>()));
        Assert.Equal("studio-desk|Desk|windows|desk/studio-desk", Fields(Members()[1]));
        Assert.EndsWith("- Now: x\n\n### desk/studio-desk\n", _text.Text);
        Assert.Contains("Adding to the group file…", steps);
    }

    [Fact]
    public async Task Given_the_machine_refuses_the_create_When_run_Then_it_fails_with_its_reason_and_the_file_is_untouched()
    {
        // Given
        var (client, rest) = Make();
        rest.Answer = (_, _, _) => throw new GatewayRpcException("POST /api/profiles", 400, "Profile 'studio-desk' already exists.");
        var addition = new MemberAddition(NewAgent(), client, () => Task.CompletedTask, _text);

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal((CreationState.Failed, "Profile 'studio-desk' already exists."), (addition.State, addition.Error));
        Assert.Equal(Group, _text.Text);
    }

    [Fact]
    public async Task Given_the_person_stops_waiting_When_the_create_is_pending_Then_it_ends_stopped_and_the_file_is_untouched()
    {
        // Given
        var (client, rest) = Make();
        rest.Answer = async (_, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return null; };
        var addition = new MemberAddition(NewAgent(), client, () => Task.CompletedTask, _text);
        var run = addition.RunAsync();

        // When
        addition.Stop();
        await run;

        // Then
        Assert.Equal(CreationState.Stopped, addition.State);
        Assert.Contains("may still finish on Tower", addition.Error);
        Assert.Equal(Group, _text.Text);
    }

    [Fact]
    public async Task Given_the_agent_is_created_but_the_group_is_gone_When_run_Then_it_fails_saying_the_agent_exists()
    {
        // Given
        var (client, _) = Make();
        var addition = new MemberAddition(NewAgent(), client, () => { _text.Gone = true; return Task.CompletedTask; }, _text);

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal(CreationState.Failed, addition.State);
        Assert.Contains("“studio-desk” was created on Tower", addition.Error);
        Assert.Contains("no longer in the store", addition.Error);
    }

    [Fact]
    public async Task Given_an_existing_agent_When_run_Then_its_instructions_are_never_touched_and_the_member_is_written()
    {
        // Given
        var (client, rest) = Make();
        var addition = new MemberAddition(Existing(), client, () => Task.CompletedTask, _text);

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal(CreationState.Done, addition.State);
        Assert.Empty(rest.Calls);
        Assert.Equal("helper|Desk|windows|desk/helper", Fields(Members()[1]));
    }

    [Fact]
    public async Task Given_the_agents_id_When_an_existing_agent_is_added_Then_the_member_is_written_with_its_agent_id()
    {
        // Given
        var (client, _) = Make();
        var addition = new MemberAddition(Existing(), client, () => Task.CompletedTask, _text, agentId: _ => Task.FromResult<string?>("0f8e4b2a-1111-4222-8333-944455556666"));

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal(CreationState.Done, addition.State);
        Assert.Equal("0f8e4b2a-1111-4222-8333-944455556666", Members()[1].AgentId);
        Assert.Contains("    reach: desk/helper\n    agent_id: 0f8e4b2a-1111-4222-8333-944455556666\n", _text.Text);
    }

    [Theory]
    [InlineData("machine")]
    [InlineData("file")]
    [InlineData("unreadable")]
    public async Task Given_the_agents_id_cannot_be_read_or_made_When_an_existing_agent_is_added_Then_it_fails_with_that_reason_and_the_group_file_is_not_changed(string how)
    {
        // Given
        var (client, _) = Make();
        Func<CancellationToken, Task<string?>> agentId = how switch
        {
            "machine" => _ => throw new MachineFilesException("refused"),
            "file" => _ => throw new GroupEditException("odd id file"),
            _ => _ => Task.FromResult<string?>(null),
        };
        var wrote = false;
        var addition = new MemberAddition(Existing(), client, () => Task.CompletedTask, _text, _ => { wrote = true; return Task.CompletedTask; }, agentId);

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal(CreationState.Failed, addition.State);
        Assert.StartsWith("Couldn't add desk/helper: it has no agent id (", addition.Error);
        Assert.Contains(how switch { "machine" => "refused", "file" => "odd id file", _ => "isn't one Mercury can read" }, addition.Error);
        Assert.Equal(Group, _text.Text);
        Assert.False(wrote);
    }

    [Fact]
    public async Task Given_a_new_agent_whose_id_cannot_be_had_When_added_Then_it_says_the_agent_was_created_but_not_added_and_the_group_file_is_not_changed()
    {
        // Given
        var (client, _) = Make();
        var addition = new MemberAddition(NewAgent(), client, () => Task.CompletedTask, _text, agentId: _ => Task.FromResult<string?>(null));

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal(CreationState.Failed, addition.State);
        Assert.Contains("“studio-desk” was created on Tower, but it wasn't added to the group: it has no agent id", addition.Error);
        Assert.Contains("Add it again with “Existing agent”.", addition.Error);
        Assert.Equal(Group, _text.Text);
    }

    [Fact]
    public async Task Given_a_rules_writer_When_run_Then_the_rules_file_is_written_after_the_member_is_in_the_group_file()
    {
        // Given
        var (client, _) = Make();
        var membersWhenWritten = -1;
        var addition = new MemberAddition(Existing(), client, () => Task.CompletedTask, _text, _ => { membersWhenWritten = Members().Count; return Task.CompletedTask; });
        var steps = new List<string>();
        addition.Changed += () => steps.Add(addition.Step);

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal(2, membersWhenWritten);
        Assert.Contains("Writing its rules file…", steps);
        Assert.Equal(CreationState.Done, addition.State);
    }

    [Fact]
    public async Task Given_the_rules_file_cannot_be_written_When_run_Then_the_member_is_still_added_and_the_detail_says_it_follows_later()
    {
        // Given
        var (client, _) = Make();
        var addition = new MemberAddition(Existing(), client, () => Task.CompletedTask, _text, _ => throw new MachineFilesException("disk full"));

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal((CreationState.Done, (string?)null), (addition.State, addition.Error));
        Assert.Contains("disk full", addition.Detail);
        Assert.Equal(2, Members().Count);
    }

    [Fact]
    public async Task Given_the_group_file_refuses_the_member_When_run_Then_no_rules_file_is_written()
    {
        // Given
        var (client, _) = Make();
        var wrote = false;
        var addition = new MemberAddition(Existing("scribe") with { FileMachine = "laptop" }, client, () => Task.CompletedTask, _text, _ => { wrote = true; return Task.CompletedTask; });

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal(CreationState.Failed, addition.State);
        Assert.False(wrote);
    }

    [Fact]
    public async Task Given_the_agent_is_already_a_member_When_run_Then_it_fails_before_calling_the_machine()
    {
        // Given
        var (client, rest) = Make();
        var addition = new MemberAddition(Existing("scribe") with { FileMachine = "laptop" }, client, () => Task.CompletedTask, _text);

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal(CreationState.Failed, addition.State);
        Assert.Contains("already in the group", addition.Error);
        Assert.Empty(rest.Calls);
        Assert.Equal(Group, _text.Text);
    }

    [Fact]
    public async Task Given_the_person_stops_waiting_before_the_create_starts_When_run_Then_it_ends_stopped_without_a_second_request()
    {
        // Given
        var (client, rest) = Make();
        rest.Answer = async (_, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return null; };
        var addition = new MemberAddition(NewAgent(), client, () => Task.CompletedTask, _text);
        addition.Stop();

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal(CreationState.Stopped, addition.State);
        Assert.Equal(Group, _text.Text);
    }

    [Fact]
    public async Task Given_the_group_is_gone_before_anything_is_done_When_run_Then_it_fails_without_calling_the_machine()
    {
        // Given
        var (client, rest) = Make();
        _text.Gone = true;
        var addition = new MemberAddition(NewAgent(), client, () => Task.CompletedTask, _text);

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal(CreationState.Failed, addition.State);
        Assert.StartsWith("Couldn't read the group file", addition.Error);
        Assert.Empty(rest.Calls);
    }

    [Fact]
    public async Task Given_a_blank_clone_source_When_run_Then_the_create_names_no_source_agent()
    {
        // Given
        var (client, rest) = Make();
        var addition = new MemberAddition(NewAgent() with { CloneFrom = "" }, client, () => Task.CompletedTask, _text);

        // When
        await addition.RunAsync();

        // Then
        Assert.Null(rest.Calls[0].Body!["clone_from"]);
    }

    [Fact]
    public void Given_a_blank_clone_source_When_previewed_Then_the_create_has_no_source()
    {
        // When
        var preview = (NewAgent() with { CloneFrom = "" }).Preview();

        // Then
        Assert.Null(preview["create"]!["clone_from"]);
    }

    [Fact]
    public async Task Given_something_unexpected_breaks_the_run_When_run_Then_it_ends_failed_instead_of_spinning_forever()
    {
        // Given
        var (client, _) = Make();
        var addition = new MemberAddition(NewAgent(), client, () => throw new InvalidOperationException("boom"), _text);

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal(CreationState.Failed, addition.State);
        Assert.Contains("boom", addition.Error);
    }

    [Fact]
    public async Task Given_a_new_agent_whose_profile_is_already_a_member_When_run_Then_nothing_is_created()
    {
        // Given
        var (client, rest) = Make();
        var addition = new MemberAddition(NewAgent("scribe") with { FileMachine = "Laptop" }, client, () => Task.CompletedTask, _text);

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal(CreationState.Failed, addition.State);
        Assert.Empty(rest.Calls);
    }
}
