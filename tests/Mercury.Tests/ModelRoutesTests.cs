using System.Text.Json.Nodes;
using Mercury.Core.Agents;
using Mercury.Core.Gateway;
using Mercury.Core.Settings;

namespace Mercury.Tests;

public class ModelRoutesTests
{
    private const string Routing = """
        {"configured":"model_map","blocked_reason":null,
         "backends":[{"name":"default","available":true,"builtin":true},{"name":"model_map","available":true,"reason":"","builtin":false}],
         "model_map":{"options":[
           {"name":"fast","description":"Cheap and quick.","provider":"prov-a","model":"small","api_key":"«redacted:abcd…wxyz»","service_tier":"fast"},
           {"name":"deep","description":"Slow and careful.","provider":"prov-b","model":"big","reasoning_effort":"high","fallback_providers":["x"]}],
          "default":"fast"},
         "profile_routes":{"profiles":[],"default":null},"profiles":["default"]}
        """;

    private static RoutingState State(string json = Routing) => ModelRoutes.Parse(JsonNode.Parse(json));

    [Fact]
    public void Given_the_routing_route_When_parsed_Then_mode_routes_default_and_key_flag_come_out_in_order()
    {
        // Given / When
        var s = State();

        // Then
        Assert.Equal((true, true, "fast", (string?)null), (s.IsOn, s.ModelRoutesAvailable, s.Default, s.BlockedReason));
        Assert.Equal(["fast", "deep"], s.Routes.Select(r => r.Name));
        Assert.Equal(("prov-a", "small", "", true), (s.Routes[0].Provider, s.Routes[0].Model, s.Routes[0].Effort, s.Routes[0].KeySet));
        Assert.Equal(("high", false), (s.Routes[1].Effort, s.Routes[1].KeySet));
    }

    [Fact]
    public void Given_no_backend_or_plugin_When_parsed_Then_routes_are_off_and_say_why_they_cannot_be_turned_on()
    {
        // Given
        var json = """{"configured":"","backends":[{"name":"default","available":true},{"name":"model_map","available":false,"reason":"Plugin is off."}],"model_map":{"options":[],"default":null}}""";

        // When
        var s = State(json);

        // Then
        Assert.Equal(("default", false, "Plugin is off.", 0), (s.Backend, s.ModelRoutesAvailable, s.UnavailableReason, s.Routes.Count));
        Assert.False(s.IsOn);
    }

    [Fact]
    public void Given_a_plugin_that_is_not_listed_When_parsed_Then_the_reason_names_the_plugin_and_a_blocked_backend_is_kept()
    {
        // Given / When
        var s = State("""{"configured":"model_map","blocked_reason":"plugin missing","backends":[{"name":"default","available":true}]}""");

        // Then
        Assert.Equal(("plugin missing", false), (s.BlockedReason, s.ModelRoutesAvailable));
        Assert.Contains("Advanced Delegation", s.UnavailableReason);
    }

    [Fact]
    public void Given_a_route_with_extra_keys_When_written_back_Then_nothing_is_dropped_and_the_key_preview_goes_back_unchanged()
    {
        // Given
        var route = State().Routes[0];

        // When
        var json = (route with { Description = " Cheaper. " }).ToJson();

        // Then
        Assert.Equal("Cheaper.", json["description"]!.GetValue<string>());
        Assert.Equal("fast", json["service_tier"]!.GetValue<string>());
        Assert.Equal("«redacted:abcd…wxyz»", json["api_key"]!.GetValue<string>());
        Assert.Equal("fast", json["original_name"]!.GetValue<string>());
    }

    [Fact]
    public void Given_a_cleared_effort_and_a_blank_provider_When_written_Then_those_keys_are_left_out_and_a_new_route_has_no_original_name()
    {
        // Given
        var route = (ModelRoute.Blank("fresh") with { Description = "d", Model = "m", Provider = " ", Effort = "" });

        // When
        var json = route.ToJson();

        // Then
        Assert.Equal(["name", "description", "model"], json.Select(p => p.Key));
    }

    [Fact]
    public void Given_a_route_entry_that_is_not_an_object_When_parsed_Then_it_is_skipped()
    {
        // Given / When
        var s = State("""{"model_map":{"options":["junk",{"name":"ok","description":"d","model":"m","provider":"p"}]}}""");

        // Then
        Assert.Equal(["ok"], s.Routes.Select(r => r.Name));
    }

    [Fact]
    public void Given_padded_text_in_a_stored_route_When_read_Then_it_is_trimmed()
    {
        // Given / When
        var route = ModelRoute.From(JsonNode.Parse("""{"name":" fast ","description":" d ","model":" m ","provider":" p ","reasoning_effort":" low ","base_url":" http://x "}"""))!;

        // Then
        Assert.Equal(("fast", "d", "m", "p", "low", "http://x"), (route.Name, route.Description, route.Model, route.Provider, route.Effort, route.BaseUrl));
        Assert.Equal("fast", route.OriginalName);
    }

    [Fact]
    public void Given_a_route_filled_in_with_padding_When_written_Then_every_field_goes_trimmed_and_none_is_lost()
    {
        // Given
        var route = ModelRoute.Blank(" fast ") with { Description = " d ", Model = " m ", Provider = " p ", Effort = " high ", BaseUrl = " http://x " };

        // When
        var json = route.ToJson();

        // Then
        Assert.Equal(("fast", "d", "m", "p", "high", "http://x"), (json["name"]!.GetValue<string>(), json["description"]!.GetValue<string>(),
            json["model"]!.GetValue<string>(), json["provider"]!.GetValue<string>(), json["reasoning_effort"]!.GetValue<string>(), json["base_url"]!.GetValue<string>()));
    }

    [Fact]
    public void Given_a_new_route_that_carries_a_stale_original_name_When_written_Then_the_stale_name_is_dropped()
    {
        // Given
        var route = ModelRoute.Blank("fresh") with { Description = "d", Model = "m", Provider = "p", Rest = new JsonObject { ["original_name"] = "old" } };

        // When
        var json = route.ToJson();

        // Then
        Assert.False(json.ContainsKey("original_name"));
    }

    [Fact]
    public void Given_blank_values_in_the_routing_read_When_parsed_Then_blocked_reason_and_default_are_absent_and_no_reason_shows_when_available()
    {
        // Given / When
        var s = State("""{"configured":"model_map","blocked_reason":" ","backends":[{"name":"model_map","available":true}],"model_map":{"options":[],"default":" "}}""");

        // Then
        Assert.Null(s.BlockedReason);
        Assert.Null(s.Default);
        Assert.Null(s.UnavailableReason);
    }

    [Theory]
    [InlineData("", "d", "m", "p", "needs a name")]
    [InlineData("two words", "d", "m", "p", "can't have spaces")]
    [InlineData("deep", "d", "m", "p", "names must be unique")]
    [InlineData("new", " ", "m", "p", "needs a description")]
    [InlineData("new", "d", " ", "p", "needs a model")]
    [InlineData("new", "d", "m", " ", "needs a provider")]
    public void Given_an_incomplete_route_When_checked_Then_the_first_problem_is_named(string name, string description, string model, string provider, string expected)
    {
        // Given
        var route = ModelRoute.Blank(name) with { Description = description, Model = model, Provider = provider };

        // When
        var problem = ModelRoutes.Problem(route, ["deep"]);

        // Then
        Assert.Contains(expected, problem);
    }

    [Fact]
    public void Given_names_padded_with_spaces_When_checked_Then_they_still_count_as_the_same_name()
    {
        // Given
        var route = ModelRoute.Blank(" deep ") with { Description = "d", Model = "m", Provider = "p" };

        // When
        var problem = ModelRoutes.Problem(route, [" deep"]);

        // Then
        Assert.Contains("names must be unique", problem);
    }

    [Fact]
    public void Given_a_route_with_only_an_endpoint_When_checked_Then_it_needs_no_provider()
    {
        // Given
        var route = ModelRoute.Blank("local") with { Description = "d", Model = "m", BaseUrl = "http://127.0.0.1:1/v1" };

        // When / Then
        Assert.Null(ModelRoutes.Problem(route, []));
    }

    [Fact]
    public void Given_a_list_with_two_routes_of_one_name_When_checked_Then_the_whole_list_is_refused()
    {
        // Given
        var s = State();
        var bad = s with { Routes = [s.Routes[0], s.Routes[1] with { Name = "fast" }] };

        // When / Then
        Assert.Contains("unique", ModelRoutes.Problem(bad));
        Assert.Null(ModelRoutes.Problem(s));
    }

    [Fact]
    public void Given_an_empty_list_When_a_route_is_added_Then_it_becomes_the_default_and_a_second_goes_last()
    {
        // Given
        var empty = State() with { Routes = [], Default = null };
        var first = ModelRoute.Blank("a");
        var second = ModelRoute.Blank("b");

        // When
        var one = ModelRoutes.Add(empty, first);
        var two = ModelRoutes.Add(one, second);

        // Then
        Assert.Equal(("a", "a"), (one.Default, one.Routes[0].Name));
        Assert.Equal(["a", "b"], two.Routes.Select(r => r.Name));
        Assert.Equal("a", two.Default);
    }

    [Fact]
    public void Given_the_default_route_When_removed_Then_the_first_remaining_route_is_the_default()
    {
        // Given
        var s = State();

        // When
        var next = ModelRoutes.Remove(s, "fast");
        var none = ModelRoutes.Remove(next, "deep");

        // Then
        Assert.Equal(["deep"], next.Routes.Select(r => r.Name));
        Assert.Equal("deep", next.Default);
        Assert.Equal((0, (string?)null), (none.Routes.Count, none.Default));
    }

    [Fact]
    public void Given_another_route_is_the_default_When_a_different_route_is_removed_Then_the_default_stays()
    {
        // Given
        var s = State() with { Default = "deep" };

        // When
        var next = ModelRoutes.Remove(s, "fast");

        // Then
        Assert.Equal("deep", next.Default);
    }

    [Fact]
    public void Given_the_last_route_as_default_When_the_first_is_removed_Then_the_default_is_kept()
    {
        // Given
        var s = ModelRoutes.Add(State(), ModelRoute.Blank("c")) with { Default = "c" };

        // When
        var next = ModelRoutes.Remove(s, "fast");

        // Then
        Assert.Equal("c", next.Default);
    }

    [Fact]
    public void Given_a_default_that_no_route_has_When_a_route_is_added_Then_the_first_route_becomes_the_default()
    {
        // Given
        var s = State() with { Default = "ghost" };

        // When
        var next = ModelRoutes.Add(s, ModelRoute.Blank("c"));

        // Then
        Assert.Equal("fast", next.Default);
    }

    [Fact]
    public void Given_three_routes_When_moved_Then_the_order_changes_and_the_ends_stay_put()
    {
        // Given
        var s = ModelRoutes.Add(State(), ModelRoute.Blank("c"));

        // When
        var up = ModelRoutes.Move(s, "c", -1);
        var down = ModelRoutes.Move(s, "fast", 1);
        var topUp = ModelRoutes.Move(s, "fast", -1);
        var bottomDown = ModelRoutes.Move(s, "c", 1);
        var unknown = ModelRoutes.Move(s, "zzz", 1);

        // Then
        Assert.Equal(["fast", "c", "deep"], up.Routes.Select(r => r.Name));
        Assert.Equal(["deep", "fast", "c"], down.Routes.Select(r => r.Name));
        Assert.Same(s, topUp);
        Assert.Same(s, bottomDown);
        Assert.Same(s, unknown);
    }

    [Fact]
    public void Given_a_route_name_When_made_default_Then_only_a_known_one_is_accepted()
    {
        // Given
        var s = State();

        // When
        var ok = ModelRoutes.MakeDefault(s, "deep");
        var no = ModelRoutes.MakeDefault(s, "ghost");

        // Then
        Assert.Equal("deep", ok.Default);
        Assert.Equal("fast", no.Default);
    }

    [Fact]
    public void Given_the_default_route_When_renamed_Then_the_default_follows_and_the_old_name_is_sent_for_the_key()
    {
        // Given
        var s = State();

        // When
        var next = ModelRoutes.Replace(s, "fast", r => r with { Name = "quick" });
        var body = ModelRoutes.Body(next.Routes, next.Default);

        // Then
        Assert.Equal("quick", next.Default);
        Assert.Equal("fast", body["options"]![0]!["original_name"]!.GetValue<string>());
        Assert.Equal("quick", body["default"]!.GetValue<string>());
    }

    [Fact]
    public void Given_another_route_edited_When_replaced_Then_the_default_is_unchanged()
    {
        // Given
        var s = State();

        // When
        var next = ModelRoutes.Replace(s, "deep", r => r with { Name = "deeper" });

        // Then
        Assert.Equal("fast", next.Default);
    }

    [Fact]
    public void Given_no_default_When_the_body_is_built_Then_the_default_key_is_left_out()
    {
        // Given / When
        var body = ModelRoutes.Body([], null);

        // Then
        Assert.Equal(["options"], body.Select(p => p.Key));
    }

    [Fact]
    public void Given_taken_names_When_a_new_one_is_asked_Then_it_is_the_first_free_route_number()
    {
        // Given / When / Then
        Assert.Equal("route-1", ModelRoutes.NextName([]));
        Assert.Equal("route-3", ModelRoutes.NextName(["route-2", "fast"]));
        Assert.Equal("route-4", ModelRoutes.NextName(["route-2", "route-3"]));
    }

    // --- the client ---

    private sealed class Rest : IRestClient
    {
        public readonly List<(string Method, string Path, JsonNode? Body, string? Home)> Calls = [];
        public Func<string, string, JsonNode?, JsonNode?> Answer = (_, _, _) => new JsonObject();
        public Func<string, string, JsonNode?, Task> Gate = (_, _, _) => Task.CompletedTask;

        public Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default)
        {
            Calls.Add(("GET", path, null, profileHome));
            return Task.FromResult(new RestResponse(Answer("GET", path, null), null, false));
        }

        public async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default)
        {
            var copy = body?.DeepClone();
            Calls.Add((method.Method, path, copy, profileHome));
            await Gate(method.Method, path, copy);
            return Answer(method.Method, path, copy);
        }

        public void Dispose() { }
    }

    private sealed class NoRpc : IGatewayRpc
    {
        public Task<JsonNode?> RequestAsync(string method, JsonObject? parameters = null, TimeSpan? timeout = null, CancellationToken ct = default) => Task.FromResult<JsonNode?>(null);
    }

    private static (AgentsClient Client, Rest Http) Make(bool local = true)
    {
        var rest = new Rest();
        rest.Answer = (m, p, body) => p == "/api/profiles" ? JsonNode.Parse("""{"profiles":[{"name":"coder","path":"/h/p/coder"}]}""")
            : m == "GET" ? JsonNode.Parse(Routing)
            : p.StartsWith("/api/delegation/backends/model_map") ? new JsonObject { ["ok"] = true, ["model_map"] = body!.DeepClone() }
            : new JsonObject();
        return (new AgentsClient(rest, new NoRpc(), local), rest);
    }

    [Fact]
    public async Task Given_this_device_When_routing_is_read_Then_the_route_names_the_agent_and_the_ticket_is_for_its_home()
    {
        // Given
        var (client, rest) = Make();
        await client.ListAsync();

        // When
        var s = await client.RoutingAsync("coder");

        // Then
        Assert.Equal(("GET", "/api/delegation/routing?profile=coder", "/h/p/coder"), (rest.Calls[^1].Method, rest.Calls[^1].Path, rest.Calls[^1].Home));
        Assert.Equal(2, s.Routes.Count);
    }

    [Fact]
    public async Task Given_a_remote_When_the_backend_is_switched_Then_a_put_with_the_backend_goes_and_no_home_is_sent()
    {
        // Given
        var (client, rest) = Make(local: false);
        await client.ListAsync();

        // When
        await client.SetDelegationBackendAsync("coder", "model_map");

        // Then
        var call = rest.Calls[^1];
        Assert.Equal(("PUT", "/api/delegation/backend?profile=coder", (string?)null), (call.Method, call.Path, call.Home));
        Assert.Equal("model_map", call.Body!["backend"]!.GetValue<string>());
    }

    [Fact]
    public async Task Given_this_device_When_the_backend_and_the_routes_are_written_Then_both_ride_the_agents_own_ticket()
    {
        // Given
        var (client, rest) = Make(local: true);
        await client.ListAsync();

        // When
        await client.SetDelegationBackendAsync("coder", "default");
        await client.SaveModelRoutesAsync("coder", State().Routes, "fast");

        // Then
        Assert.Equal(["/h/p/coder", "/h/p/coder"], rest.Calls.Where(c => c.Method == "PUT").Select(c => c.Home));
    }

    [Fact]
    public async Task Given_a_list_When_saved_Then_the_whole_list_and_default_go_in_one_put_and_what_was_stored_comes_back()
    {
        // Given
        var (client, rest) = Make();
        var s = State();

        // When
        var (routes, def) = await client.SaveModelRoutesAsync("coder", s.Routes, s.Default);

        // Then
        var call = rest.Calls[^1];
        Assert.Equal(("PUT", "/api/delegation/backends/model_map?profile=coder"), (call.Method, call.Path));
        Assert.Equal(2, call.Body!["options"]!.AsArray().Count);
        Assert.Equal("fast", call.Body["default"]!.GetValue<string>());
        Assert.Equal(["fast", "deep"], routes.Select(r => r.Name));
        Assert.Equal("fast", def);
    }

    // --- the editor's model ---

    private static async Task<(ModelRoutesModel Model, Rest Http)> Loaded()
    {
        var (client, rest) = Make();
        var model = new ModelRoutesModel(client, "coder");
        await model.LoadAsync();
        return (model, rest);
    }

    private static List<JsonNode?> Puts(Rest rest) => [.. rest.Calls.Where(c => c.Method == "PUT").Select(c => c.Body)];

    [Fact]
    public async Task Given_a_loaded_list_When_an_edit_is_made_Then_it_shows_before_the_machine_answers()
    {
        // Given
        var (model, rest) = await Loaded();
        var release = new TaskCompletionSource();
        rest.Gate = (_, _, _) => release.Task;

        // When
        var write = model.EditAsync(s => ModelRoutes.Remove(s, "deep"));

        // Then
        Assert.Equal(["fast"], model.State!.Routes.Select(r => r.Name));
        Assert.False(write.IsCompleted);
        release.SetResult();
        await write;
    }

    [Fact]
    public async Task Given_an_edit_that_makes_a_bad_list_When_made_Then_it_is_refused_with_the_reason_and_nothing_is_written()
    {
        // Given
        var (model, rest) = await Loaded();

        // When
        var e = await Assert.ThrowsAsync<SettingInputException>(() => model.EditAsync(s => ModelRoutes.Replace(s, "deep", r => r with { Model = "" })));

        // Then
        Assert.Contains("needs a model", e.Message);
        Assert.Empty(Puts(rest));
        Assert.Equal("big", model.State!.Routes[1].Model);
    }

    [Fact]
    public async Task Given_two_quick_edits_When_the_first_is_slow_Then_they_reach_the_machine_in_the_order_made()
    {
        // Given
        var (model, rest) = await Loaded();
        var release = new TaskCompletionSource();
        var first = true;
        rest.Gate = async (_, _, _) => { if (first) { first = false; await release.Task; } };

        // When
        var a = model.EditAsync(s => ModelRoutes.Move(s, "deep", -1));
        var b = model.EditAsync(s => ModelRoutes.MakeDefault(s, "deep"));
        await Task.Delay(50);
        var beforeRelease = Puts(rest).Count;
        release.SetResult();
        await Task.WhenAll(a, b);

        // Then
        Assert.Equal(1, beforeRelease);
        var puts = Puts(rest);
        Assert.Equal(("deep", "fast"), (puts[0]!["options"]![0]!["name"]!.GetValue<string>(), puts[0]!["default"]!.GetValue<string>()));
        Assert.Equal("deep", puts[1]!["default"]!.GetValue<string>());
    }

    [Fact]
    public async Task Given_a_saved_edit_When_the_machine_answers_Then_what_it_stored_replaces_the_screen_state()
    {
        // Given
        var (model, rest) = await Loaded();
        rest.Answer = (m, p, body) => m == "PUT"
            ? new JsonObject { ["model_map"] = JsonNode.Parse("""{"options":[{"name":"stored","description":"d","model":"m","provider":"p"}],"default":"stored"}""") }
            : JsonNode.Parse(Routing);

        // When
        await model.EditAsync(s => ModelRoutes.Remove(s, "deep"));

        // Then
        Assert.Equal(["stored"], model.State!.Routes.Select(r => r.Name));
        Assert.Equal("stored", model.State.Default);
    }

    [Fact]
    public async Task Given_a_newer_edit_queued_When_an_older_save_answers_Then_the_answer_does_not_undo_the_newer_edit()
    {
        // Given
        var (model, rest) = await Loaded();
        var release = new TaskCompletionSource();
        var first = true;
        rest.Gate = async (_, _, _) => { if (first) { first = false; await release.Task; } };

        // When
        var a = model.EditAsync(s => ModelRoutes.Move(s, "deep", -1));
        var b = model.EditAsync(s => ModelRoutes.MakeDefault(s, "deep"));
        release.SetResult();
        await a;
        var afterOlder = model.State!.Default;
        await b;

        // Then
        Assert.Equal("deep", afterOlder);
        Assert.Equal("deep", model.State.Default);
    }

    [Fact]
    public async Task Given_a_refused_write_When_it_fails_Then_the_machines_own_routes_are_read_back_and_the_error_surfaces()
    {
        // Given
        var (model, rest) = await Loaded();
        rest.Answer = (m, p, body) => m == "PUT" ? throw new HttpRequestException("refused") : JsonNode.Parse(Routing);

        // When
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => model.EditAsync(s => ModelRoutes.Remove(s, "deep")));

        // Then
        Assert.Equal("refused", failure.Message);
        Assert.Equal(["fast", "deep"], model.State!.Routes.Select(r => r.Name));
    }

    [Fact]
    public async Task Given_a_failed_write_and_a_failed_read_back_When_it_fails_Then_the_original_error_still_surfaces()
    {
        // Given
        var (model, rest) = await Loaded();
        rest.Answer = (m, p, body) => throw new HttpRequestException(m == "PUT" ? "put refused" : "read refused");

        // When
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => model.EditAsync(s => ModelRoutes.Remove(s, "deep")));

        // Then
        Assert.Equal("put refused", failure.Message);
    }

    [Fact]
    public async Task Given_a_failed_first_write_When_a_second_edit_follows_Then_it_is_still_sent()
    {
        // Given
        var (model, rest) = await Loaded();
        var calls = 0;
        rest.Answer = (m, p, body) => m == "PUT" && ++calls == 1 ? throw new HttpRequestException("refused")
            : m == "PUT" ? new JsonObject { ["model_map"] = body!.DeepClone() } : JsonNode.Parse(Routing);
        var gate = new TaskCompletionSource();
        rest.Gate = (m, _, _) => m == "PUT" && calls == 0 ? gate.Task : Task.CompletedTask;

        // When
        var a = model.EditAsync(s => ModelRoutes.Remove(s, "deep"));
        var b = model.EditAsync(s => ModelRoutes.MakeDefault(s, "fast"));
        gate.SetResult();
        await Assert.ThrowsAsync<HttpRequestException>(() => a);
        await b;

        // Then
        Assert.Equal(2, Puts(rest).Count);
    }

    [Fact]
    public async Task Given_routes_off_When_turned_on_Then_the_backend_is_written_as_model_map_and_off_writes_default()
    {
        // Given
        var (model, rest) = await Loaded();
        rest.Answer = (m, p, body) => JsonNode.Parse(Routing.Replace("\"configured\":\"model_map\"", "\"configured\":\"default\""));
        await model.LoadAsync();

        // When
        await model.SetModeAsync(true);
        var on = model.State!.IsOn;
        await model.SetModeAsync(false);

        // Then
        Assert.True(on);
        Assert.False(model.State.IsOn);
        Assert.Equal(["model_map", "default"], Puts(rest).Select(b => b!["backend"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Given_a_blocked_routes_mode_When_switched_Then_the_blocked_reason_is_cleared_at_once()
    {
        // Given
        var (model, rest) = await Loaded();
        rest.Answer = (m, p, b) => JsonNode.Parse(Routing.Replace("\"blocked_reason\":null", "\"blocked_reason\":\"plugin off\""));
        await model.LoadAsync();
        var before = model.State!.BlockedReason;

        // When
        await model.SetModeAsync(false);

        // Then
        Assert.Equal("plugin off", before);
        Assert.Null(model.State.BlockedReason);
    }

    [Fact]
    public async Task Given_the_plugin_unavailable_When_routes_are_turned_on_Then_it_is_refused_with_the_reason_and_nothing_is_written()
    {
        // Given
        var (model, rest) = await Loaded();
        rest.Answer = (m, p, b) => JsonNode.Parse("""{"configured":"default","backends":[{"name":"model_map","available":false,"reason":"Plugin is off."}],"model_map":{"options":[]}}""");
        await model.LoadAsync();

        // When
        var e = await Assert.ThrowsAsync<SettingInputException>(() => model.SetModeAsync(true));

        // Then
        Assert.Equal("Plugin is off.", e.Message);
        Assert.Empty(Puts(rest));
        Assert.False(model.State!.IsOn);
    }

    [Fact]
    public async Task Given_a_refused_mode_write_When_it_fails_Then_the_mode_goes_back_to_what_the_machine_holds()
    {
        // Given
        var (model, rest) = await Loaded();
        rest.Answer = (m, p, b) => m == "PUT" ? throw new HttpRequestException("no") : JsonNode.Parse(Routing);

        // When
        await Assert.ThrowsAsync<HttpRequestException>(() => model.SetModeAsync(false));

        // Then
        Assert.True(model.State!.IsOn);
    }

    [Fact]
    public async Task Given_nothing_loaded_When_an_edit_or_mode_change_is_made_Then_it_says_the_routes_haven_not_loaded()
    {
        // Given
        var (client, _) = Make();
        var model = new ModelRoutesModel(client, "coder");

        // When / Then
        Assert.Contains("haven't loaded", (await Assert.ThrowsAsync<SettingInputException>(() => model.EditAsync(s => s))).Message);
        Assert.Contains("haven't loaded", (await Assert.ThrowsAsync<SettingInputException>(() => model.SetModeAsync(true))).Message);
    }

    [Fact]
    public async Task Given_a_listener_When_an_edit_is_made_Then_it_is_told_at_once()
    {
        // Given
        var (model, _) = await Loaded();
        var told = 0;
        model.Changed += () => told++;

        // When
        await model.EditAsync(s => ModelRoutes.MakeDefault(s, "deep"));

        // Then
        Assert.True(told >= 1);
    }
}
