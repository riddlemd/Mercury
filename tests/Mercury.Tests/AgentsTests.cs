using System.Text.Json.Nodes;
using Mercury.Core.Agents;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class AgentParseTests
{
    [Fact]
    public void Given_the_profiles_route_When_parsed_Then_agents_come_default_first_then_by_label_with_their_names()
    {
        // Given
        var body = JsonNode.Parse("""
            {"profiles":[
              {"name":"zeta","path":"/h/zeta","is_default":false,"model":"m1","provider":"p1","skill_count":3,"display_name":"","bot_title":"Alpha Bot","ui_meta":{"hermes-bots":{"color":"#00f279"}}},
              {"name":"default","path":"/h","is_default":true,"skill_count":70,"display_name":"","bot_title":""},
              {"name":"coder","path":"/h/coder","is_default":false,"display_name":"Code Helper","bot_title":null},
              {"path":"/nameless"}
            ],"unfinished_deletes":[{"name":"old","path":"/h/old","message":"busy"}]}
            """);

        // When
        var directory = AgentParse.Directory(body);

        // Then
        Assert.Equal(["default:Hermes", "zeta:Alpha Bot", "coder:Code Helper"], directory.Agents.Select(a => $"{a.Name}:{a.Label}"));
        Assert.Equal(("#00f279", 3, "m1", "/h/zeta"), (directory.Agents[1].Color, directory.Agents[1].SkillCount, directory.Agents[1].Model, directory.Agents[1].Path));
        Assert.Equal([new UnfinishedDelete("old", "busy")], directory.UnfinishedDeletes);
    }

    [Fact]
    public void Given_a_bot_title_and_a_display_name_When_parsed_Then_the_bot_title_names_the_agent()
    {
        // Given
        var body = JsonNode.Parse("""{"profiles":[{"name":"x","display_name":"Display","bot_title":"Bot Title"}]}""");

        // When / Then
        Assert.Equal("Bot Title", AgentParse.Directory(body).Agents[0].Label);
    }

    [Fact]
    public void Given_a_bot_title_only_in_the_appearance_When_parsed_Then_it_names_the_agent()
    {
        // Given
        var body = JsonNode.Parse("""{"profiles":[{"name":"x","is_default":false,"ui_meta":{"hermes-bots":{"title":"From Meta"}}}]}""");

        // When / Then
        Assert.Equal("From Meta", AgentParse.Directory(body).Agents[0].Label);
    }

    [Fact]
    public void Given_a_config_record_When_read_Then_only_the_pages_fields_come_out_with_their_defaults()
    {
        // Given
        var config = JsonNode.Parse("""
            {"model":{"default":"claude-x","provider":"anthropic"},"display":{"personality":" "},"tts":{"provider":"edge","streaming":{"min_len":3},"edge":{},"openai":{"api_key":"secret"}},
             "memory":{"memory_enabled":false},"terminal":{"cwd":"."},"agent":{"personalities":{"pirate":{},"concise":{}}}}
            """);

        // When
        var s = AgentParse.Settings(config);

        // Then
        Assert.Equal(("claude-x", (string?)null, "edge", "smart", false, true, (string?)null), (s.Model, s.Personality, s.Voice, s.ApprovalMode, s.MemoryEnabled, s.UserProfileEnabled, s.Workspace));
        Assert.Equal([.. Personalities.BuiltIn], s.Personalities);
        Assert.Equal(["edge", "openai"], s.Voices);
    }

    [Fact]
    public void Given_no_custom_personalities_When_listed_Then_the_built_ins_are_offered_in_hermes_order()
    {
        // Given / When
        var names = Personalities.Available(JsonNode.Parse("""{"agent":{"personalities":{}}}"""));

        // Then
        Assert.Equal(["helpful", "concise", "technical", "creative", "teacher", "kawaii", "catgirl", "pirate", "shakespeare", "surfer", "noir", "uwu", "philosopher", "hype"], names);
    }

    [Fact]
    public void Given_custom_personalities_in_both_blocks_When_listed_Then_they_follow_the_built_ins_folded_once_without_neutral_names()
    {
        // Given
        var config = JsonNode.Parse("""
            {"personalities":{" Grumpy ":"x","None":"y","Sage":"wise"},
             "agent":{"personalities":{"grumpy":{"system_prompt":"z"},"Pirate":"arr","Zen":"calm","default":"d"}}}
            """);

        // When
        var names = Personalities.Available(config);

        // Then
        Assert.Equal([.. Personalities.BuiltIn, "grumpy", "sage", "zen"], names);
    }

    [Theory]
    [InlineData("pirate", "pirate", true)]
    [InlineData("  Pirate ", "pirate", true)]
    [InlineData("none", "", true)]
    [InlineData("", "", true)]
    [InlineData("undead librarian", "undead librarian", false)]
    public void Given_a_saved_personality_When_matched_against_the_list_Then_it_is_folded_and_flagged_when_unknown(string saved, string folded, bool known)
    {
        // Given
        var available = Personalities.Available(null);

        // When
        var (name, isKnown) = Personalities.Selected(saved, available);

        // Then
        Assert.Equal((folded, known), (name, isKnown));
    }

    [Fact]
    public void Given_a_plain_model_string_and_a_workspace_When_read_Then_both_show()
    {
        // Given / When
        var s = AgentParse.Settings(JsonNode.Parse("""{"model":"gpt-x","approvals":{"mode":"manual"},"terminal":{"cwd":"/work"}}"""));

        // Then
        Assert.Equal(("gpt-x", "manual", "/work"), (s.Model, s.ApprovalMode, s.Workspace));
    }

    [Fact]
    public void Given_the_collection_routes_When_parsed_Then_each_row_keeps_its_state()
    {
        // Given / When
        var skills = AgentParse.Skills(JsonNode.Parse("""[{"name":"b","category":"Z","enabled":true},{"name":"a","category":"A","enabled":false,"locked":true},{"description":"no name"}]"""));
        var toolsets = AgentParse.Toolsets(JsonNode.Parse("""[{"name":"web","label":"Web","enabled":true,"configured":false,"tools":["fetch",""]},{"name":"plain","enabled":false}]"""));
        var apps = AgentParse.ChatApps(JsonNode.Parse("""{"platforms":[{"id":"matrix","name":"Matrix","enabled":true,"configured":true,"state":"connected"},{"id":"x"}]}"""));
        var plugins = AgentParse.Plugins(JsonNode.Parse("""{"plugins":[{"key":"z","name":"Zed","status":"not enabled"},{"key":"a","name":"Ace","status":"enabled"}]}"""));

        // Then
        Assert.Equal(["a:A:False:True", "b:Z:True:False"], skills.Select(s => $"{s.Name}:{s.Category}:{s.Enabled}:{s.Locked}"));
        Assert.Equal(("Web", false, true), (toolsets[0].Label, toolsets[0].Configured, toolsets[0].Available));
        Assert.Equal(["fetch"], toolsets[0].Tools);
        Assert.Equal(("plain", true), (toolsets[1].Label, toolsets[1].Configured));
        Assert.Equal(["matrix:True:True", "x:False:False"], apps.Select(a => $"{a.Id}:{a.Enabled}:{a.Configured}"));
        Assert.Equal(["Ace", "Zed"], plugins.Select(p => p.Name));
        Assert.True(plugins[0].Enabled);
    }

    [Fact]
    public void Given_routines_When_parsed_Then_paused_and_failing_are_told_apart()
    {
        // Given
        var body = JsonNode.Parse("""
            [{"id":"1","name":"Morning","schedule_display":"every day 9:00","enabled":true,"state":"scheduled","next_run_at":"2026-12-17T15:00:00+00:00"},
             {"id":"2","schedule":"0 * * * *","enabled":false,"state":"scheduled","last_status":"error"},
             {"id":"3","name":"Held","state":"paused"}]
            """);

        // When
        var routines = AgentParse.Routines(body);

        // Then
        Assert.Equal(["1:Morning:every day 9:00:False:False", "2:2:0 * * * *:True:True", "3:Held::True:False"],
            routines.Select(r => $"{r.Id}:{r.Name}:{r.Schedule}:{r.Paused}:{r.Failing}"));
        Assert.Equal(new DateTimeOffset(2026, 12, 17, 15, 0, 0, TimeSpan.Zero), routines[0].NextRunAt);
    }

    [Fact]
    public void Given_routines_with_executions_When_parsed_Then_a_claimed_running_or_live_run_is_in_flight()
    {
        // Given
        var body = JsonNode.Parse("""
            [{"id":"a","latest_execution":{"status":"running"}},
             {"id":"b","latest_execution":{"status":"claimed"}},
             {"id":"c","latest_execution":{"status":"refused"},"live_execution":{"id":"x","status":"running"}},
             {"id":"d","latest_execution":{"status":"succeeded"}},
             {"id":"e"}]
            """);

        // When
        var running = AgentParse.Routines(body).Select(r => r.Running).ToList();

        // Then
        Assert.Equal([true, true, true, false, false], running);
    }
}

public class AgentNamesTests
{
    [Theory]
    [InlineData("My Agent!", "my-agent-")]
    [InlineData("--Coder", "coder")]
    [InlineData("__x_y", "x_y")]
    [InlineData("ÄBC", "-bc")]
    public void Given_typed_text_When_slugged_Then_it_becomes_a_name_shape(string typed, string slug)
    {
        // Given / When / Then
        Assert.Equal(slug.TrimStart('-'), AgentNames.Slug(typed));
    }

    [Theory]
    [InlineData("", "Name is required.")]
    [InlineData("-x", "Invalid name. Lowercase letters, digits, hyphens, and underscores. Must start with a letter or digit.")]
    [InlineData("Upper", "Invalid name. Lowercase letters, digits, hyphens, and underscores. Must start with a letter or digit.")]
    [InlineData("default", "“default” is reserved by Hermes. Pick another name.")]
    [InlineData("sudo", "“sudo” is reserved by Hermes. Pick another name.")]
    public void Given_a_name_the_gateway_refuses_When_checked_Then_the_reason_is_given(string name, string problem)
    {
        // Given / When / Then
        Assert.Equal(problem, AgentNames.Problem(name));
    }

    [Theory]
    [InlineData("coder")]
    [InlineData("9lives")]
    [InlineData("a_b-c")]
    public void Given_a_good_name_When_checked_Then_there_is_no_problem(string name)
    {
        // Given / When / Then
        Assert.Null(AgentNames.Problem(name));
    }

    [Fact]
    public void Given_a_name_of_64_or_65_characters_When_checked_Then_only_65_is_refused()
    {
        // Given / When / Then
        Assert.Null(AgentNames.Problem(new string('a', 64)));
        Assert.NotNull(AgentNames.Problem(new string('a', 65)));
    }
}

public class AgentsClientTests
{
    [Theory]
    [InlineData("POST", "/api/profiles", "native-profile-create")]
    [InlineData("PATCH", "/api/profiles/coder", "native-profile-registry")]
    [InlineData("DELETE", "/api/profiles/coder/", "native-profile-registry")]
    [InlineData("PUT", "/api/profiles/coder/soul", "native-http")]
    [InlineData("DELETE", "/api/profiles/coder/soul", "native-http")]
    [InlineData("GET", "/api/profiles", "native-http")]
    [InlineData("POST", "/api/profiles/import", "native-http")]
    [InlineData("DELETE", "/api/cron/jobs/1?profile=coder&exact_profile=true", "native-http")]
    [InlineData("PATCH", "/api/profiles/", "native-http")]
    public void Given_a_local_request_When_its_ticket_is_chosen_Then_registry_operations_get_their_own_grant(string method, string path, string purpose)
    {
        // Given / When / Then
        Assert.Equal(purpose, NativeHttpClient.Purpose(new HttpMethod(method), path));
    }

    [Fact]
    public async Task Given_this_device_When_an_agent_is_renamed_or_deleted_Then_the_ticket_is_for_that_agents_home()
    {
        // Given
        var (client, rest, _) = Make(local: true);
        await client.ListAsync();

        // When
        await client.RenameAsync("coder", "builder");
        await client.DeleteAsync("coder");

        // Then
        Assert.Equal(["/h/profiles/coder", "/h/profiles/coder"], rest.Calls.Skip(1).Select(c => c.Home));
    }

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

    private sealed class Rpc : IGatewayRpc
    {
        public readonly List<(string Method, string Params)> Calls = [];
        public Func<string, JsonObject?, JsonNode?> Answer = (_, _) => new JsonObject();

        public Task<JsonNode?> RequestAsync(string method, JsonObject? parameters = null, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            Calls.Add((method, parameters?.ToJsonString() ?? ""));
            return Task.FromResult(Answer(method, parameters));
        }
    }

    private const string Profiles = """{"profiles":[{"name":"default","path":"/h","is_default":true},{"name":"coder","path":"/h/profiles/coder","is_default":false}]}""";

    [Fact]
    public async Task Given_a_job_When_created_updated_or_its_targets_read_Then_each_calls_its_route_for_that_agent()
    {
        // Given
        var (client, rest, _) = Make();
        await client.ListAsync();
        rest.Answer = (m, p) => p.StartsWith("/api/cron/delivery-targets") ? JsonNode.Parse("""{"targets":[{"id":"local","name":"Local"}]}""") : new JsonObject();

        // When
        await client.CreateRoutineAsync("coder", new JsonObject { ["prompt"] = "p", ["schedule"] = "30m" });
        await client.UpdateRoutineAsync("coder", "j 1", new JsonObject { ["name"] = "n" });
        var targets = await client.DeliveryTargetsAsync("coder");

        // Then
        Assert.Equal([
            "POST /api/cron/jobs?profile=coder {\"prompt\":\"p\",\"schedule\":\"30m\"}",
            "PUT /api/cron/jobs/j%201?profile=coder&exact_profile=true {\"updates\":{\"name\":\"n\"}}",
            "GET /api/cron/delivery-targets?profile=coder ",
        ], rest.Calls.Skip(1).Select(c => $"{c.Method} {c.Path} {c.Body}"));
        Assert.Equal("local", Assert.Single(targets).Id);
    }

    [Fact]
    public async Task Given_this_device_and_no_agent_list_yet_When_jobs_are_read_Then_the_agents_home_ticket_is_used()
    {
        // Given
        var (client, rest, _) = Make(local: true);

        // When
        await client.RoutinesAsync("coder");

        // Then
        Assert.Equal(("GET", "/h/profiles/coder"), (rest.Calls[^1].Method, rest.Calls[^1].Home));
        Assert.Equal("/api/cron/jobs?profile=coder", rest.Calls[^1].Path);
    }

    private static (AgentsClient Client, Rest Http, Rpc Rpc) Make(bool local = true)
    {
        var rest = new Rest();
        rest.Answer = (m, p) => p == "/api/profiles" ? JsonNode.Parse(Profiles) : new JsonObject();
        var rpc = new Rpc();
        return (new AgentsClient(rest, rpc, local), rest, rpc);
    }

    [Fact]
    public async Task Given_this_device_When_an_agents_settings_are_read_Then_the_route_names_it_and_the_ticket_is_for_its_home()
    {
        // Given
        var (client, rest, _) = Make(local: true);
        await client.ListAsync();

        // When
        await client.GetConfigAsync("coder");

        // Then
        Assert.Equal(("GET", "/api/config?profile=coder", "/h/profiles/coder"), (rest.Calls[^1].Method, rest.Calls[^1].Path, rest.Calls[^1].Home));
    }

    [Fact]
    public async Task Given_this_device_and_agents_never_listed_When_an_agents_instructions_are_read_Then_the_ticket_is_for_its_home()
    {
        // Given
        var (client, rest, _) = Make(local: true);

        // When
        await client.GetSoulAsync("coder");

        // Then
        Assert.Equal(("GET", "/api/profiles/coder/soul", "/h/profiles/coder"), (rest.Calls[^1].Method, rest.Calls[^1].Path, rest.Calls[^1].Home));
    }

    [Fact]
    public async Task Given_this_device_and_agents_never_listed_When_an_agents_instructions_are_saved_Then_the_ticket_is_for_its_home()
    {
        // Given
        var (client, rest, _) = Make(local: true);

        // When
        await client.SaveSoulAsync("coder", "text");

        // Then
        Assert.Equal(("PUT", "/api/profiles/coder/soul", "/h/profiles/coder"), (rest.Calls[^1].Method, rest.Calls[^1].Path, rest.Calls[^1].Home));
    }

    [Fact]
    public async Task Given_a_remote_When_an_agents_instructions_are_saved_Then_agents_are_not_listed_and_no_home_is_sent()
    {
        // Given
        var (client, rest, _) = Make(local: false);

        // When
        await client.SaveSoulAsync("coder", "text");

        // Then
        Assert.Equal([("PUT", "/api/profiles/coder/soul", (string?)null)], rest.Calls.Select(c => (c.Method, c.Path, c.Home)));
    }

    [Fact]
    public async Task Given_a_remote_When_an_agents_settings_are_read_Then_no_home_is_sent()
    {
        // Given
        var (client, rest, _) = Make(local: false);
        await client.ListAsync();

        // When
        await client.SkillsAsync("coder");

        // Then
        Assert.Equal(("/api/skills?profile=coder", (string?)null), (rest.Calls[^1].Path, rest.Calls[^1].Home));
    }

    [Fact]
    public async Task Given_a_config_field_When_saved_Then_only_that_nested_key_is_sent()
    {
        // Given
        var (client, rest, _) = Make();

        // When
        await client.SetConfigAsync("coder", "approvals.mode", "manual");

        // Then
        Assert.Equal(("PUT", "/api/config?profile=coder", """{"config":{"approvals":{"mode":"manual"}}}"""), (rest.Calls[^1].Method, rest.Calls[^1].Path, rest.Calls[^1].Body));
    }

    [Fact]
    public async Task Given_a_new_agent_When_created_Then_the_body_carries_its_name_clone_and_instructions()
    {
        // Given
        var (client, rest, _) = Make();
        rest.Answer = (_, _) => JsonNode.Parse("""{"ok":true,"soul_set":true}""");

        // When
        await client.CreateAsync("helper", "default", "Be brief.");
        await client.CreateAsync("blank", null, "  ");

        // Then
        Assert.Equal(("POST", "/api/profiles", """{"name":"helper","clone_from":"default","soul":"Be brief."}"""), (rest.Calls[0].Method, rest.Calls[0].Path, rest.Calls[0].Body));
        Assert.Equal("""{"name":"blank","clone_from":null}""", rest.Calls[1].Body);
    }

    [Theory]
    [InlineData("""{"ok":true,"soul_set":false}""")]
    [InlineData("""{"ok":true}""")]
    public async Task Given_an_older_gateway_that_ignored_the_instructions_When_created_Then_they_are_written_after(string answer)
    {
        // Given
        var (client, rest, _) = Make();
        rest.Answer = (m, p) => p == "/api/profiles" && m == "POST" ? JsonNode.Parse(answer) : new JsonObject();

        // When
        await client.CreateAsync("helper", null, "Be brief.");

        // Then
        Assert.Equal(("PUT", "/api/profiles/helper/soul", """{"content":"Be brief."}"""), (rest.Calls[^1].Method, rest.Calls[^1].Path, rest.Calls[^1].Body));
    }

    [Fact]
    public async Task Given_a_gateway_that_set_the_instructions_When_created_Then_they_are_not_written_twice()
    {
        // Given
        var (client, rest, _) = Make();
        rest.Answer = (m, p) => JsonNode.Parse("""{"ok":true,"soul_set":true}""");

        // When
        await client.CreateAsync("helper", null, "Be brief.");

        // Then
        Assert.Single(rest.Calls);
    }

    [Fact]
    public async Task Given_agent_actions_When_run_Then_each_calls_its_route()
    {
        // Given
        var (client, rest, _) = Make();
        await client.ListAsync();

        // When
        await client.RenameAsync("coder", "builder");
        await client.DeleteAsync("coder");
        await client.SaveSoulAsync("coder", "Hi");
        await client.SetSkillAsync("coder", "git", false);
        await client.SetToolsetAsync("coder", "web search", true);
        await client.RoutineActionAsync("coder", "j1", "pause");
        await client.DeleteRoutineAsync("coder", "j1");

        // Then
        Assert.Equal([
            "PATCH /api/profiles/coder {\"new_name\":\"builder\"}",
            "DELETE /api/profiles/coder ",
            "PUT /api/profiles/coder/soul {\"content\":\"Hi\"}",
            "PUT /api/skills/toggle?profile=coder {\"name\":\"git\",\"enabled\":false,\"profile\":\"coder\"}",
            "PUT /api/tools/toolsets/web%20search?profile=coder {\"enabled\":true,\"profile\":\"coder\"}",
            "POST /api/cron/jobs/j1/pause?profile=coder&exact_profile=true {}",
            "DELETE /api/cron/jobs/j1?profile=coder&exact_profile=true ",
        ], rest.Calls.Skip(1).Select(c => $"{c.Method} {c.Path} {c.Body}"));
    }

    [Fact]
    public async Task Given_the_default_agent_or_an_unknown_routine_action_When_asked_Then_it_is_refused_before_any_call()
    {
        // Given
        var (client, rest, _) = Make();

        // When / Then
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.DeleteAsync("default"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.RoutineActionAsync("coder", "j1", "explode"));
        Assert.Empty(rest.Calls);
    }

    [Fact]
    public async Task Given_a_model_that_needs_consent_When_set_Then_the_warning_comes_back_and_a_confirmed_resend_says_so()
    {
        // Given
        var (client, rest, _) = Make();
        rest.Answer = (m, p) => p.StartsWith("/api/model/set", StringComparison.Ordinal)
            ? JsonNode.Parse("""{"ok":false,"confirm_required":true,"confirm_message":"Trains on your data."}""") : new JsonObject();

        // When
        var first = await client.SetModelAsync("coder", "nous", "x1");
        rest.Answer = (_, _) => JsonNode.Parse("""{"ok":true}""");
        var second = await client.SetModelAsync("coder", "nous", "x1", confirmed: true);

        // Then
        Assert.Equal(new ModelChange(false, true, "Trains on your data."), first);
        Assert.Equal(new ModelChange(true, false, null), second);
        Assert.Equal("""{"scope":"main","provider":"nous","model":"x1","confirm_expensive_model":true}""", rest.Calls[^1].Body);
        Assert.Equal("/api/model/set?profile=coder", rest.Calls[^1].Path);
    }

    [Fact]
    public async Task Given_plugins_When_listed_and_toggled_Then_the_socket_method_is_scoped_to_the_agent()
    {
        // Given
        var (client, _, rpc) = Make();
        rpc.Answer = (m, p) => p?["action"]?.ToString() == "toggle" ? JsonNode.Parse("""{"ok":true,"restart_required":true}""") : JsonNode.Parse("""{"plugins":[]}""");

        // When
        await client.PluginsAsync("coder");
        var restart = await client.SetPluginAsync("coder", "web", true);

        // Then
        Assert.True(restart);
        Assert.Equal([
            "plugins.manage {\"action\":\"list\",\"profile\":\"coder\"}",
            "plugins.manage {\"action\":\"toggle\",\"key\":\"web\",\"enable\":true,\"profile\":\"coder\"}",
        ], rpc.Calls.Select(c => $"{c.Method} {c.Params}"));
    }

    [Fact]
    public async Task Given_an_appearance_When_the_color_is_set_Then_the_block_is_merged_at_its_revision_without_assets()
    {
        // Given
        var (client, _, rpc) = Make();
        rpc.Answer = (m, _) => m == "profiles.list"
            ? JsonNode.Parse("""{"profiles":[{"name":"coder","ui_meta":{"hermes-bots":{"title":"Coder","color":"#000","chat":"x","pet":"y"}},"ui_meta_revisions":{"hermes-bots":4}}]}""")
            : JsonNode.Parse("""{"ok":true,"applied":{}}""");

        // When
        await client.SetColorAsync("coder", "#00f279");

        // Then
        Assert.Equal("""{"name":"coder","ui_meta":{"hermes-bots":{"title":"Coder","color":"#00f279","custom":true}},"ui_meta_expected_revisions":{"hermes-bots":4}}""", rpc.Calls[^1].Params);
    }

    [Fact]
    public async Task Given_an_appearance_When_the_display_name_is_set_Then_only_the_title_changes_at_its_revision()
    {
        // Given
        var (client, _, rpc) = Make();
        rpc.Answer = (m, _) => m == "profiles.list"
            ? JsonNode.Parse("""{"profiles":[{"name":"coder","ui_meta":{"hermes-bots":{"title":"Coder","color":"#000","chat":"x"}},"ui_meta_revisions":{"hermes-bots":2}}]}""")
            : JsonNode.Parse("""{"ok":true,"applied":{}}""");

        // When
        await client.SetTitleAsync("coder", "  Coder (Mac) #1 ");

        // Then
        Assert.Equal("""{"name":"coder","ui_meta":{"hermes-bots":{"title":"Coder (Mac) #1","color":"#000"}},"ui_meta_expected_revisions":{"hermes-bots":2}}""", rpc.Calls[^1].Params);
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "profiles.rename");
    }

    [Fact]
    public async Task Given_an_appearance_with_a_title_When_the_display_name_is_cleared_Then_the_title_is_removed()
    {
        // Given
        var (client, _, rpc) = Make();
        rpc.Answer = (m, _) => m == "profiles.list"
            ? JsonNode.Parse("""{"profiles":[{"name":"coder","ui_meta":{"hermes-bots":{"title":"Coder","color":"#000"}},"ui_meta_revisions":{"hermes-bots":2}}]}""")
            : JsonNode.Parse("""{"ok":true,"applied":{}}""");

        // When
        await client.SetTitleAsync("coder", "   ");

        // Then
        Assert.Equal("""{"name":"coder","ui_meta":{"hermes-bots":{"color":"#000"}},"ui_meta_expected_revisions":{"hermes-bots":2}}""", rpc.Calls[^1].Params);
    }

    [Fact]
    public async Task Given_a_revision_conflict_When_the_color_is_set_Then_it_rereads_and_retries_then_gives_up_after_three()
    {
        // Given
        var (client, _, rpc) = Make();
        var configures = 0;
        rpc.Answer = (m, _) => m == "profiles.list"
            ? JsonNode.Parse("""{"profiles":[{"name":"coder","ui_meta_revisions":{}}]}""")
            : (++configures < 3 ? JsonNode.Parse("""{"applied":{"ui_meta_conflicts":["hermes-bots"]}}""") : JsonNode.Parse("""{"applied":{}}"""));

        // When
        await client.SetColorAsync("coder", "#fff");
        configures = -10;
        var error = await Assert.ThrowsAsync<GatewayRpcException>(() => client.SetColorAsync("coder", "#fff"));

        // Then
        Assert.Equal(3 + 3, rpc.Calls.Count(c => c.Method == "profiles.configure"));
        Assert.Equal("The agent appearance could not be saved.", error.Reason);
    }

    private static (AgentsClient Client, Rpc Rpc) MakeWithAppearance(string appearance)
    {
        var (client, _, rpc) = Make();
        rpc.Answer = (m, _) => m == "profiles.list"
            ? JsonNode.Parse("""{"profiles":[{"name":"coder","ui_meta":{"hermes-bots":""" + appearance + """},"ui_meta_revisions":{"hermes-bots":6}}]}""")
            : JsonNode.Parse("""{"ok":true,"applied":{}}""");
        return (client, rpc);
    }

    [Fact]
    public async Task Given_an_appearance_When_a_glyph_is_set_Then_it_is_trimmed_and_the_other_keys_are_kept_at_the_revision()
    {
        // Given
        var (client, rpc) = MakeWithAppearance("""{"title":"Coder","color":"#000","custom":true,"chat":"x"}""");

        // When
        await client.SetGlyphAsync("coder", "  🙂 ");

        // Then
        Assert.Equal("""{"name":"coder","ui_meta":{"hermes-bots":{"title":"Coder","color":"#000","custom":true,"glyph":"\uD83D\uDE42"}},"ui_meta_expected_revisions":{"hermes-bots":6}}""", rpc.Calls[^1].Params);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task Given_an_appearance_with_a_glyph_When_it_is_cleared_Then_the_key_is_removed_and_the_others_are_kept(string? blank)
    {
        // Given
        var (client, rpc) = MakeWithAppearance("""{"title":"Coder","glyph":"k","color":"#000"}""");

        // When
        await client.SetGlyphAsync("coder", blank);

        // Then
        Assert.Equal("""{"name":"coder","ui_meta":{"hermes-bots":{"title":"Coder","color":"#000"}},"ui_meta_expected_revisions":{"hermes-bots":6}}""", rpc.Calls[^1].Params);
    }

    private sealed class StoringRpc : IGatewayRpc
    {
        public JsonObject Meta = [];
        public long Revision;
        public readonly TaskCompletionSource FirstRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _lists;

        public async Task<JsonNode?> RequestAsync(string method, JsonObject? parameters = null, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            if (method == "profiles.list")
            {
                // The read is taken now; the first one then waits, as a slow gateway answer would.
                var snapshot = new JsonObject { ["profiles"] = new JsonArray(new JsonObject
                {
                    ["name"] = "coder",
                    ["ui_meta"] = new JsonObject { ["hermes-bots"] = Meta.DeepClone() },
                    ["ui_meta_revisions"] = new JsonObject { ["hermes-bots"] = Revision },
                }) };
                if (++_lists == 1)
                {
                    FirstRead.SetResult();
                    await Gate.Task;
                }
                return snapshot;
            }
            if (parameters?["ui_meta_expected_revisions"]?["hermes-bots"]?.GetValue<long>() != Revision)
                return new JsonObject { ["applied"] = new JsonObject { ["ui_meta_conflicts"] = new JsonArray("hermes-bots") } };
            Meta = (JsonObject)parameters!["ui_meta"]!["hermes-bots"]!.DeepClone();
            Revision++;
            return new JsonObject { ["applied"] = new JsonObject() };
        }
    }

    [Fact]
    public async Task Given_a_glyph_save_still_out_When_the_glyph_is_cleared_Then_the_clear_applies_after_it_and_wins()
    {
        // Given
        var rpc = new StoringRpc();
        var client = new AgentsClient(new Rest(), rpc, local: true);
        var set = client.SetGlyphAsync("coder", "Q");
        await rpc.FirstRead.Task;

        // When
        var clear = client.SetGlyphAsync("coder", "");
        await Task.Delay(50);
        rpc.Gate.SetResult();
        await Task.WhenAll(set, clear);

        // Then
        Assert.False(rpc.Meta.ContainsKey("glyph"));
        Assert.Equal(2, rpc.Revision);
    }
}

public class AgentsPageStateTests
{
    [Fact]
    public void Given_no_draft_When_moving_Then_the_page_moves()
    {
        // Given
        var page = new AgentsPageState();

        // When
        var moved = page.Go(AgentsView.Of("local", "coder"));

        // Then
        Assert.True(moved);
        Assert.Equal(AgentsView.Of("local", "coder"), page.View);
        Assert.Null(page.Held);
    }

    [Fact]
    public void Given_an_unsaved_draft_When_moving_Then_the_move_is_held_until_discarded()
    {
        // Given
        var page = new AgentsPageState();
        page.Go(AgentsView.Of("local", "coder"));
        page.Loaded("old");
        page.Edit("new");

        // When
        var moved = page.Go(AgentsView.Directory);
        var heldView = page.View;
        page.Discard();

        // Then
        Assert.False(moved);
        Assert.Equal(AgentsView.Of("local", "coder"), heldView);
        Assert.Equal((AgentsView.Directory, false, "old"), (page.View, page.Dirty, page.Text));
    }

    [Fact]
    public void Given_a_held_move_When_keeping_editing_Then_the_draft_and_place_stay()
    {
        // Given
        var page = new AgentsPageState();
        page.Go(AgentsView.Of("local", "coder"));
        page.Loaded("old");
        page.Edit("new");
        page.Go(AgentsView.Directory);

        // When
        page.KeepEditing();

        // Then
        Assert.Equal((AgentsView.Of("local", "coder"), (AgentsView?)null, "new", true), (page.View, page.Held, page.Text, page.Dirty));
    }

    [Fact]
    public void Given_typing_back_to_the_saved_text_When_moving_Then_nothing_is_held()
    {
        // Given
        var page = new AgentsPageState();
        page.Loaded("same");
        page.Edit("other");
        page.Edit("same");

        // When / Then
        Assert.False(page.Dirty);
        Assert.True(page.Go(AgentsView.Directory));
    }

    [Fact]
    public void Given_leaving_the_page_with_a_draft_When_discarded_Then_the_leave_runs_and_the_page_resets_to_the_directory()
    {
        // Given
        var page = new AgentsPageState();
        page.Go(AgentsView.Of("local", "coder"));
        page.Loaded("old");
        page.Edit("new");
        var left = 0;

        // When
        var now = page.TryLeave(() => left++);
        var before = left;
        page.Discard();

        // Then
        Assert.Equal((false, 0, 1), (now, before, left));
        Assert.Equal(AgentsView.Directory, page.View);
    }

    [Fact]
    public void Given_leaving_the_page_with_a_draft_When_keeping_editing_Then_the_leave_never_runs()
    {
        // Given
        var page = new AgentsPageState();
        page.Go(AgentsView.Of("local", "coder"));
        page.Loaded("old");
        page.Edit("new");
        var left = 0;
        page.TryLeave(() => left++);

        // When: later, an ordinary move is held and discarded
        page.KeepEditing();
        page.Go(AgentsView.Of("local", "other"));
        page.Discard();

        // Then
        Assert.Equal(0, left);
        Assert.Equal(AgentsView.Of("local", "other"), page.View);
    }

    [Fact]
    public void Given_a_save_started_before_more_typing_When_the_typing_came_back_to_the_saved_text_Then_the_draft_clears()
    {
        // Given
        var page = new AgentsPageState();
        page.Loaded("v1");
        page.Edit("v2");
        var revision = page.Revision;
        page.Edit("v3");
        page.Edit("v2");

        // When
        page.Saved("v2", revision);

        // Then
        Assert.False(page.Dirty);
    }

    [Fact]
    public void Given_no_draft_When_leaving_Then_the_leave_runs_at_once()
    {
        // Given
        var page = new AgentsPageState();
        var left = 0;

        // When / Then
        Assert.True(page.TryLeave(() => left++));
        Assert.Equal(1, left);
    }

    [Fact]
    public void Given_a_save_When_nothing_was_typed_meanwhile_Then_the_draft_clears_else_it_stays()
    {
        // Given
        var page = new AgentsPageState();
        page.Loaded("v1");
        page.Edit("v2");
        var revision = page.Revision;

        // When
        page.Edit("v3");
        page.Saved("v2", revision);
        var stillDirty = page.Dirty;
        var revision2 = page.Revision;
        page.Saved("v3", revision2);

        // Then
        Assert.True(stillDirty);
        Assert.Equal((false, "v3"), (page.Dirty, page.Text));
    }
}

public class AgentSummariesTests
{
    [Fact]
    public void Given_counts_When_summarized_Then_rows_read_as_the_reference_client()
    {
        // Given / When / Then
        Assert.Equal(("None", "3 of 5 on"), (AgentSummaries.OnOf(0, 0), AgentSummaries.OnOf(3, 5)));
        Assert.Equal(("None", "1 on", "2 on"), (AgentSummaries.Plugins([]), AgentSummaries.Plugins([new("a", "A", "", "enabled", "", null)]),
            AgentSummaries.Plugins([new("a", "A", "", "enabled", "", null), new("b", "B", "", "enabled", "", null), new("c", "C", "", "disabled", "", null)])));
    }

    [Theory]
    [InlineData(0, 1, "today · 1 message")]
    [InlineData(1, 2, "yesterday · 2 messages")]
    [InlineData(29, 5, "29 days ago · 5 messages")]
    [InlineData(30, 5, "1 Jan 2026 · 5 messages")]
    public void Given_an_archived_chat_When_its_line_is_made_Then_it_says_when_and_how_long(int daysAgo, int messages, string line)
    {
        // Given
        var now = new DateTimeOffset(2026, 1, 31, 12, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 1, 31)));
        var chat = new ArchivedChat("s", "T", now.AddDays(-daysAgo), messages);

        // When / Then
        Assert.Equal(line, AgentSummaries.ArchivedLine(chat, now));
        Assert.Equal("3 messages", AgentSummaries.ArchivedLine(chat with { LastActive = null, Messages = 3 }, now));
    }

    [Theory]
    [InlineData(false, "…abcd", "Not set")]
    [InlineData(true, " ", "Set")]
    [InlineData(true, null, "Set")]
    [InlineData(true, " …abcd ", "…abcd")]
    public void Given_a_key_When_its_state_is_shown_Then_only_its_last_characters_or_whether_it_is_set_show(bool isSet, string? redacted, string text)
    {
        // Given / When / Then
        Assert.Equal(text, AgentSummaries.KeyState(isSet, redacted));
    }
}
