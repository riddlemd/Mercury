using System.Text.Json.Nodes;
using Mercury.Core.Agents;
using Mercury.Core.Gateway;
using Mercury.Core.Groups;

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
    public void Given_a_group_and_rules_When_the_block_is_made_Then_markers_wrap_the_rules()
    {
        Assert.Equal("<!-- collab-group:riftway -->\nBe kind.\n<!-- /collab-group:riftway -->", GroupMembership.Block("Riftway", "Be kind."));
    }

    [Fact]
    public void Given_a_group_When_the_new_agents_instructions_are_made_Then_an_identity_line_comes_before_the_block()
    {
        // When
        var soul = GroupMembership.Soul("Riftway Crew", "riftway", "Desk", "Be kind.");

        // Then
        Assert.Equal("You are a member of the “Riftway Crew” collaboration group, working on Desk.\n\n<!-- collab-group:riftway -->\nBe kind.\n<!-- /collab-group:riftway -->\n", soul);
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
    public void Given_instructions_without_the_block_When_appended_Then_it_follows_after_a_blank_line()
    {
        Assert.Equal("Be brief.\n\n<!-- collab-group:g -->\nR\n<!-- /collab-group:g -->\n", GroupMembership.AppendBlock("Be brief.\n", "g", "R"));
    }

    [Fact]
    public void Given_empty_instructions_When_appended_Then_the_block_is_the_whole_text()
    {
        Assert.Equal("<!-- collab-group:g -->\nR\n<!-- /collab-group:g -->\n", GroupMembership.AppendBlock("", "g", "R"));
    }

    [Fact]
    public void Given_instructions_that_already_have_the_block_When_appended_Then_nothing_changes()
    {
        Assert.Null(GroupMembership.AppendBlock("<!-- collab-group:g -->\nold\n<!-- /collab-group:g -->", "g", "new"));
    }

    [Fact]
    public void Given_typed_platforms_When_parsed_Then_commas_split_but_not_inside_parentheses()
    {
        Assert.Equal(["macOS", "linux (Docker, arm64)", "web"], GroupMembership.ParsePlatforms(" macOS, linux (Docker, arm64) , , web,"));
    }

    [Fact]
    public void Given_brackets_and_a_stray_closer_When_platforms_are_parsed_Then_commas_split_only_at_the_top_level()
    {
        Assert.Equal(["linux [Docker, arm64]", "web)"], GroupMembership.ParsePlatforms("linux [Docker, arm64], web)"));
        Assert.Equal(["a)", "b"], GroupMembership.ParsePlatforms("a), b"));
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

public class MemberAdditionTests : IDisposable
{
    private const string Group = "---\ngroup: Studio\nmembers:\n  - name: Scribe\n    profile: scribe\n    machine: Laptop\n    platforms: [macOS]\n    reach: laptop/scribe\n---\n\n## Board\n### Scribe\n- Now: x\n";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mercury-addmember-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;

    public MemberAdditionTests()
    {
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "studio.md");
        File.WriteAllText(_path, Group);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private sealed class Rest : IRestClient
    {
        public readonly List<(string Method, string Path, JsonNode? Body)> Calls = [];
        public readonly Dictionary<string, JsonNode?> Gets = [];
        public Func<string, CancellationToken, Task>? OnGet;
        public Func<HttpMethod, string, CancellationToken, Task<JsonNode?>> Answer = (_, _, _) => Task.FromResult<JsonNode?>(new JsonObject { ["path"] = "/h/x", ["soul_set"] = true });

        public async Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default)
        {
            Calls.Add(("GET", path, null));
            if (OnGet is not null) await OnGet(path, ct);
            return new RestResponse(Gets.GetValueOrDefault(path) ?? new JsonObject(), null, false);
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
        new("studio", _path, "Studio", "tower", "Tower", "Desk", profile, profile, ["Windows"], CreateNew: true, "default", "Main agent", "Be kind.", null);

    private AddMemberRequest Existing(string profile = "helper", string? rules = "Be kind.") =>
        new("studio", _path, "Studio", "tower", "Tower", "Desk", profile, "Helper", ["Windows"], CreateNew: false, null, null, null, rules);

    private static string SoulPath(string profile) => $"/api/profiles/{profile}/soul";

    private static string Fields(GroupMember m) => $"{m.Name}|{m.Profile}|{m.Machine}|{string.Join(',', m.Platforms)}|{m.Reach}";

    private IReadOnlyList<GroupMember> Members() => GroupFileParser.Parse(File.ReadAllText(_path), "studio.md").Group!.Members;

    [Fact]
    public void Given_a_request_When_its_member_is_read_Then_it_carries_name_profile_machine_platforms_and_reach()
    {
        // When
        var member = NewAgent().Member;

        // Then
        Assert.Equal("studio-desk|studio-desk|Desk|Windows|desk/studio-desk", Fields(member));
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
    public void Given_an_existing_agent_request_When_previewed_Then_there_is_no_create_and_the_soul_edit_is_named()
    {
        // When
        var preview = Existing().Preview();

        // Then
        Assert.Null(preview["create"]);
        Assert.True(preview["addRulesToInstructions"]!.GetValue<bool>());
        Assert.False(Existing(rules: null).Preview()["addRulesToInstructions"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Given_a_new_agent_When_run_Then_it_is_created_then_the_list_refreshed_then_the_file_gets_the_member_and_a_board_heading()
    {
        // Given
        var (client, rest) = Make();
        var order = new List<string>();
        var addition = new MemberAddition(NewAgent(), client, () => { order.Add($"refresh after {rest.Calls.Count} calls, members {Members().Count}"); return Task.CompletedTask; });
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
        Assert.Equal("studio-desk|studio-desk|Desk|Windows|desk/studio-desk", Fields(Members()[1]));
        Assert.EndsWith("- Now: x\n\n### studio-desk\n", File.ReadAllText(_path));
        Assert.Contains("Adding to the group file…", steps);
    }

    [Fact]
    public async Task Given_the_machine_refuses_the_create_When_run_Then_it_fails_with_its_reason_and_the_file_is_untouched()
    {
        // Given
        var (client, rest) = Make();
        rest.Answer = (_, _, _) => throw new GatewayRpcException("POST /api/profiles", 400, "Profile 'studio-desk' already exists.");
        var addition = new MemberAddition(NewAgent(), client, () => Task.CompletedTask);

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal((CreationState.Failed, "Profile 'studio-desk' already exists."), (addition.State, addition.Error));
        Assert.Equal(Group, File.ReadAllText(_path));
    }

    [Fact]
    public async Task Given_the_person_stops_waiting_When_the_create_is_pending_Then_it_ends_stopped_and_the_file_is_untouched()
    {
        // Given
        var (client, rest) = Make();
        rest.Answer = async (_, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return null; };
        var addition = new MemberAddition(NewAgent(), client, () => Task.CompletedTask);
        var run = addition.RunAsync();

        // When
        addition.Stop();
        await run;

        // Then
        Assert.Equal(CreationState.Stopped, addition.State);
        Assert.Contains("may still finish on Tower", addition.Error);
        Assert.Equal(Group, File.ReadAllText(_path));
    }

    [Fact]
    public async Task Given_the_agent_is_created_but_the_group_file_is_gone_When_run_Then_it_fails_saying_the_agent_exists()
    {
        // Given
        var (client, _) = Make();
        var addition = new MemberAddition(NewAgent(), client, () => { File.Delete(_path); return Task.CompletedTask; });

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal(CreationState.Failed, addition.State);
        Assert.Contains("“studio-desk” was created on Tower", addition.Error);
        Assert.Contains("Couldn't read", addition.Error);
    }

    [Fact]
    public async Task Given_an_existing_agent_When_run_Then_the_block_is_appended_to_its_instructions_and_the_member_is_written()
    {
        // Given
        var (client, rest) = Make();
        rest.Gets[SoulPath("helper")] = new JsonObject { ["content"] = "Be brief.", ["exists"] = true };
        var addition = new MemberAddition(Existing(), client, () => Task.CompletedTask);

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal(CreationState.Done, addition.State);
        Assert.Equal([("GET", SoulPath("helper")), ("PUT", SoulPath("helper"))], rest.Calls.Select(c => (c.Method, c.Path)));
        Assert.Equal("Be brief.\n\n<!-- collab-group:studio -->\nBe kind.\n<!-- /collab-group:studio -->\n", rest.Calls[1].Body!["content"]!.GetValue<string>());
        Assert.Equal("Helper|helper|Desk|Windows|desk/helper", Fields(Members()[1]));
    }

    [Fact]
    public async Task Given_an_existing_agent_that_already_has_the_block_When_run_Then_its_instructions_are_not_saved_again()
    {
        // Given
        var (client, rest) = Make();
        rest.Gets[SoulPath("helper")] = new JsonObject { ["content"] = "<!-- collab-group:studio -->\nold\n<!-- /collab-group:studio -->", ["exists"] = true };
        var addition = new MemberAddition(Existing(), client, () => Task.CompletedTask);

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal(CreationState.Done, addition.State);
        Assert.DoesNotContain(rest.Calls, c => c.Method == "PUT");
        Assert.Equal(2, Members().Count);
    }

    [Fact]
    public async Task Given_an_existing_agent_and_the_box_unticked_When_run_Then_its_instructions_are_never_read()
    {
        // Given
        var (client, rest) = Make();
        var addition = new MemberAddition(Existing(rules: null), client, () => Task.CompletedTask);

        // When
        await addition.RunAsync();

        // Then
        Assert.Empty(rest.Calls);
        Assert.Equal(2, Members().Count);
    }

    [Fact]
    public async Task Given_the_instructions_cannot_be_saved_When_run_Then_it_fails_and_the_file_is_untouched()
    {
        // Given
        var (client, rest) = Make();
        rest.Answer = (_, path, _) => throw new GatewayRpcException("PUT " + path, 500, "disk full");
        var addition = new MemberAddition(Existing(), client, () => Task.CompletedTask);

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal(CreationState.Failed, addition.State);
        Assert.Contains("disk full", addition.Error);
        Assert.Equal(Group, File.ReadAllText(_path));
    }

    [Fact]
    public async Task Given_the_agent_is_already_a_member_When_run_Then_it_fails_before_touching_its_instructions()
    {
        // Given
        var (client, rest) = Make();
        var addition = new MemberAddition(Existing("scribe") with { FileMachine = "laptop" }, client, () => Task.CompletedTask);

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal(CreationState.Failed, addition.State);
        Assert.Contains("already in the group", addition.Error);
        Assert.Empty(rest.Calls);
        Assert.Equal(Group, File.ReadAllText(_path));
    }

    [Fact]
    public async Task Given_the_person_stops_waiting_before_the_create_starts_When_run_Then_it_ends_stopped_without_a_second_request()
    {
        // Given
        var (client, rest) = Make();
        rest.Answer = async (_, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return null; };
        var addition = new MemberAddition(NewAgent(), client, () => Task.CompletedTask);
        addition.Stop();

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal(CreationState.Stopped, addition.State);
        Assert.Equal(Group, File.ReadAllText(_path));
    }

    [Fact]
    public async Task Given_the_person_stops_waiting_while_instructions_are_read_When_run_Then_it_ends_stopped_and_the_file_is_untouched()
    {
        // Given
        var (client, rest) = Make();
        var reading = new TaskCompletionSource();
        rest.OnGet = async (_, ct) => { reading.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); };
        var addition = new MemberAddition(Existing(), client, () => Task.CompletedTask);
        var run = addition.RunAsync();
        await reading.Task;

        // When
        addition.Stop();
        await run;

        // Then
        Assert.Equal(CreationState.Stopped, addition.State);
        Assert.Contains("isn't in the group yet", addition.Error);
        Assert.Equal(Group, File.ReadAllText(_path));
    }

    [Fact]
    public async Task Given_the_machine_cannot_be_reached_for_the_instructions_When_run_Then_it_fails_in_plain_words_naming_the_machine()
    {
        // Given
        var (client, rest) = Make();
        rest.OnGet = (_, _) => throw new HttpRequestException("down");
        var addition = new MemberAddition(Existing(), client, () => Task.CompletedTask);

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal((CreationState.Failed, "Couldn't save Helper's instructions on Tower."), (addition.State, addition.Error));
        Assert.Equal(Group, File.ReadAllText(_path));
    }

    [Fact]
    public async Task Given_the_group_file_is_gone_before_anything_is_done_When_run_Then_it_fails_without_calling_the_machine()
    {
        // Given
        var (client, rest) = Make();
        File.Delete(_path);
        var addition = new MemberAddition(NewAgent(), client, () => Task.CompletedTask);

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal(CreationState.Failed, addition.State);
        Assert.StartsWith("Couldn't read the group file", addition.Error);
        Assert.Empty(rest.Calls);
    }

    [Fact]
    public async Task Given_an_existing_agent_and_the_file_vanishes_after_its_instructions_are_saved_When_run_Then_it_fails_without_claiming_a_create()
    {
        // Given
        var (client, rest) = Make();
        rest.OnGet = (_, _) => { File.Delete(_path); return Task.CompletedTask; };
        var addition = new MemberAddition(Existing(), client, () => Task.CompletedTask);

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal(CreationState.Failed, addition.State);
        Assert.DoesNotContain("was created", addition.Error);
        Assert.StartsWith("Couldn't read the group file", addition.Error);
    }

    [Fact]
    public void Given_a_new_agent_request_that_also_carries_rules_When_previewed_Then_no_instructions_edit_is_announced()
    {
        Assert.False((NewAgent() with { RulesToAdd = "x" }).Preview()["addRulesToInstructions"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Given_a_blank_clone_source_When_run_Then_the_create_names_no_source_agent()
    {
        // Given
        var (client, rest) = Make();
        var addition = new MemberAddition(NewAgent() with { CloneFrom = "" }, client, () => Task.CompletedTask);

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
        var addition = new MemberAddition(NewAgent(), client, () => throw new InvalidOperationException("boom"));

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
        var addition = new MemberAddition(NewAgent("scribe") with { FileMachine = "Laptop" }, client, () => Task.CompletedTask);

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal(CreationState.Failed, addition.State);
        Assert.Empty(rest.Calls);
    }
}
