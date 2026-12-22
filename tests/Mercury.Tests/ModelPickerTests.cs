using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class ModelPickerTests
{
    private static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;

    // The shape of this gateway's real model.options answer, trimmed.
    private const string Options = """
    {"model":"claude-opus-5-5","provider":"anthropic","providers":[
      {"slug":"gpubox","name":"GPUBox (local)","authenticated":true,"models":["qwen3.8-27b","qwen3.8-27b:high"],
       "capabilities":{"qwen3.8-27b":{"reasoning":true},"qwen3.8-27b:high":{"reasoning":false}}},
      {"slug":"anthropic","name":"Anthropic","authenticated":true,"models":["claude-opus-5-5","claude-sonnet-5-5"],
       "capabilities":{"claude-opus-5-5":{"reasoning":true,"fast":true}}},
      {"slug":"signed-out","name":"Nobody","authenticated":false,"models":["x"]},
      {"slug":"empty","name":"Empty","authenticated":true,"models":[]}]}
    """;

    [Fact]
    public void Given_model_options_When_parsed_Then_signed_in_providers_with_models_come_back_current_first()
    {
        // Given / When
        var catalog = ModelCatalog.Parse(J(Options));

        // Then
        Assert.Equal(["anthropic", "gpubox"], catalog.Providers.Select(p => p.Slug));
        Assert.Equal(("anthropic", "claude-opus-5-5"), (catalog.CurrentProvider, catalog.CurrentModel));
        Assert.Equal(["claude-opus-5-5", "claude-sonnet-5-5"], catalog.Providers[0].Models.Select(m => m.Id));
    }

    [Fact]
    public void Given_capabilities_When_parsed_Then_a_model_declared_without_reasoning_says_so_and_an_unknown_one_reasons()
    {
        // Given / When
        var catalog = ModelCatalog.Parse(J(Options));

        // Then
        Assert.False(catalog.Find("gpubox", "qwen3.8-27b:high")!.Reasoning);
        Assert.True(catalog.Find("gpubox", "qwen3.8-27b")!.Reasoning);
        Assert.True(catalog.Find("anthropic", "claude-sonnet-5-5")!.Reasoning);
    }

    [Fact]
    public void Given_an_agents_model_options_When_turned_into_a_picker_catalog_Then_vendors_keep_their_order_and_the_current_route_is_marked()
    {
        // Given
        IReadOnlyList<Mercury.Core.Agents.ModelProvider> options =
        [
            new("local-mlx", "Local MLX", false, ["qwen-4b"]),
            new("anthropic", "Anthropic", true, ["claude-opus-5-5", "claude-sonnet-5-5"]),
        ];

        // When
        var catalog = ModelCatalog.From(options, "claude-sonnet-5-5");

        // Then
        Assert.Equal(["local-mlx", "anthropic"], catalog.Providers.Select(p => p.Slug));
        Assert.Equal(("anthropic", "claude-sonnet-5-5"), (catalog.CurrentProvider, catalog.CurrentModel));
        Assert.Equal([("anthropic", "claude-opus-5-5"), ("anthropic", "claude-sonnet-5-5")], catalog.Providers[1].Models.Select(m => (m.Provider, m.Id)));
        Assert.Equal("Local MLX", catalog.Providers[0].Name);
    }

    [Fact]
    public void Given_a_collapsed_vendor_When_the_menu_is_built_without_a_search_Then_only_that_vendor_is_folded_and_counts_its_models()
    {
        // Given
        var catalog = ModelCatalog.Parse(J(Options));

        // When
        var menu = catalog.Menu("", new HashSet<string> { "gpubox" });

        // Then
        Assert.Equal([("anthropic", true, 2), ("gpubox", false, 2)], menu.Select(g => (g.Provider.Slug, g.Open, g.Provider.Models.Count)));
    }

    [Fact]
    public void Given_a_collapsed_vendor_When_searching_Then_its_matches_show_anyway()
    {
        // Given
        var catalog = ModelCatalog.Parse(J(Options));

        // When
        var menu = catalog.Menu("qwen", new HashSet<string> { "gpubox" });

        // Then
        Assert.Equal([("gpubox", true)], menu.Select(g => (g.Provider.Slug, g.Open)));
    }

    [Fact]
    public void Given_the_first_vendor_is_collapsed_When_enter_picks_Then_it_takes_the_first_model_that_shows()
    {
        // Given
        var catalog = ModelCatalog.Parse(J(Options));
        var anthropicFolded = new HashSet<string> { "anthropic" };

        // When
        var folded = catalog.FirstShown("", anthropicFolded);
        var searched = catalog.FirstShown("opus", anthropicFolded);
        var allFolded = catalog.FirstShown("", new HashSet<string> { "anthropic", "gpubox" });

        // Then
        Assert.Equal("qwen3.8-27b", folded?.Id);
        Assert.Equal("claude-opus-5-5", searched?.Id);
        Assert.Null(allFolded);
    }

    [Fact]
    public void Given_a_search_When_filtered_Then_models_match_by_name_or_id_and_empty_providers_drop()
    {
        // Given
        var catalog = ModelCatalog.Parse(J(Options));

        // When
        var opus = catalog.Filter("opus 5.5");
        var qwen = catalog.Filter("QWEN3.8-27B:h");
        var byProvider = catalog.Filter("gpubox");
        var all = catalog.Filter("  ");

        // Then
        Assert.Equal(["claude-opus-5-5"], opus.SelectMany(p => p.Models).Select(m => m.Id));
        Assert.Equal(["qwen3.8-27b:high"], qwen.SelectMany(p => p.Models).Select(m => m.Id));
        Assert.Equal(2, byProvider.Single().Models.Count);
        Assert.Equal(4, all.SelectMany(p => p.Models).Count());
    }

    [Fact]
    public void Given_the_same_model_id_under_two_providers_When_found_Then_the_provider_picks_which()
    {
        // Given
        var catalog = new ModelCatalog([
            new ProviderModels("a", "A", [new ModelChoice("a", "m", true)]),
            new ProviderModels("b", "B", [new ModelChoice("b", "m", false)])], "a", "m");

        // When / Then
        Assert.False(catalog.Find("b", "m")!.Reasoning);
        Assert.True(catalog.Find(null, "m")!.Reasoning);
    }

    [Theory]
    [InlineData("none", "Off")]
    [InlineData("xhigh", "XHigh")]
    [InlineData("medium", "Medium")]
    [InlineData(null, "Default")]
    public void Given_an_effort_When_labelled_Then_it_reads_as_the_reference_client_writes_it(string? effort, string label)
    {
        // Given / When / Then
        Assert.Equal(label, ModelCatalog.EffortLabel(effort));
    }

    private static async Task<(FakeRpc Rpc, ChatSession Session)> OpenAsync()
    {
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => { var s = FakeRpc.Snapshot(); s["info"] = J("""{"model":"claude-opus-5-5","provider":"anthropic","reasoning_effort":"medium","reasoning_effort_wire":"medium"}"""); return s; };
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null, "q", "a");
        rpc.Answers["model.options"] = _ => J(Options);
        var session = new ChatSession(rpc, "default", "s1", true);
        await session.OpenAsync();
        return (rpc, session);
    }

    [Fact]
    public async Task Given_an_open_chat_When_session_info_moves_the_route_Then_model_provider_and_effort_follow_and_listeners_hear()
    {
        // Given
        var (_, session) = await OpenAsync();
        var opened = (session.Model, session.Provider, session.Effort);
        var heard = 0;
        session.Changed += _ => heard++;

        // When
        session.HandleEvent(new GatewayEvent("session.info", "s1", J("""{"model":"qwen3.8-27b","provider":"gpubox","reasoning_effort":"xhigh","reasoning_effort_wire":"high"}"""), new JsonObject { ["seq"] = 40 }));

        // Then
        Assert.Equal(("claude-opus-5-5", "anthropic", "medium"), opened);
        Assert.Equal(("qwen3.8-27b", "gpubox", "xhigh", "high"), (session.Model, session.Provider, session.Effort, session.EffortWire));
        Assert.Equal(1, heard);
    }

    [Fact]
    public async Task Given_an_open_chat_When_a_model_is_picked_Then_the_model_command_names_it_and_its_provider()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Answers["session.mutate"] = _ => J("""{"revision":6,"execution_generation":4,"operation":"model","model":"qwen3.8-27b"}""");
        var catalog = await session.LoadModelsAsync();

        // When
        await session.SwitchModelAsync(catalog!.Find("gpubox", "qwen3.8-27b")!);

        // Then
        var sent = rpc.Last("session.mutate");
        Assert.Equal(("s1", "model", 3L), (sent["session_id"]!.GetValue<string>(), sent["operation"]!.GetValue<string>(), sent["expected_generation"]!.GetValue<long>()));
        Assert.Equal(("qwen3.8-27b", "gpubox"), (sent["payload"]!["model"]!.GetValue<string>(), sent["payload"]!["provider"]!.GetValue<string>()));
        Assert.False(string.IsNullOrEmpty(sent["request_id"]?.GetValue<string>()));
        Assert.Equal(("qwen3.8-27b", "gpubox", 6L, 4L), (session.Model, session.Provider, session.Revision, session.ExecutionGeneration));
        Assert.Null(session.Error);
    }

    [Fact]
    public async Task Given_the_gateway_refuses_a_switch_When_picked_Then_the_old_model_comes_back_with_the_reason()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Failures["session.mutate"] = new GatewayRpcException("session.mutate", 4009, "revision_conflict", null);

        // When
        await session.SwitchModelAsync(new ModelChoice("gpubox", "qwen3.8-27b", true));

        // Then
        Assert.Equal(("claude-opus-5-5", "anthropic"), (session.Model, session.Provider));
        Assert.Contains("revision_conflict", session.Error);
    }

    [Fact]
    public async Task Given_a_switch_needing_confirmation_When_switch_is_chosen_Then_it_is_resent_with_the_token()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        var big = new ModelChoice("anthropic", "claude-opus-5-5-1m", true);
        rpc.Answers["session.mutate"] = p => p["payload"]?["confirm"] is null
            ? J("""{"status":"confirmation_required","confirm":"tok-1","warnings":[{"kind":"cost","message":"costs 5x more"}]}""")
            : J("""{"revision":7}""");
        await session.SwitchModelAsync(big);
        var asked = (session.Model, session.ModelConfirm, session.Error);

        // When
        await session.ConfirmModelSwitchAsync();

        // Then
        Assert.Equal("claude-opus-5-5", asked.Model);
        Assert.Equal(big, asked.ModelConfirm!.Model);
        Assert.Equal("costs 5x more", asked.ModelConfirm.Message);
        Assert.Null(asked.Error);
        Assert.Equal("tok-1", rpc.Last("session.mutate")["payload"]!["confirm"]!.GetValue<string>());
        Assert.Equal("claude-opus-5-5-1m", session.Model);
        Assert.Null(session.ModelConfirm);
    }

    [Fact]
    public async Task Given_a_switch_needing_confirmation_When_cancelled_Then_the_model_stays_and_nothing_is_sent()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Answers["session.mutate"] = _ => J("""{"status":"confirmation_required","confirm":"tok-1"}""");
        await session.SwitchModelAsync(new ModelChoice("anthropic", "big", true));
        var sent = rpc.Calls.Count(c => c.Method == "session.mutate");

        // When
        session.CancelModelSwitch();
        await session.ConfirmModelSwitchAsync();

        // Then
        Assert.Null(session.ModelConfirm);
        Assert.Equal("claude-opus-5-5", session.Model);
        Assert.Equal(sent, rpc.Calls.Count(c => c.Method == "session.mutate"));
    }

    [Fact]
    public void Given_a_refusal_with_the_owners_confirm_message_When_read_Then_that_message_is_shown_under_the_question()
    {
        // Given
        var model = new ModelChoice("anthropic", "claude-opus-5-5", true);
        var refusal = J("""{"confirm_message":" Opus costs more per message. ","warnings":[{"message":"other"}]}""");

        // When
        var ask = ModelConfirmation.From(model, refusal);

        // Then
        Assert.Equal(("Switch to Claude Opus 5.5?", "Opus costs more per message."), (ask.Title, ask.Message));
    }

    [Fact]
    public void Given_a_refusal_without_any_reason_When_read_Then_a_plain_confirmation_line_is_shown()
    {
        // Given
        var model = new ModelChoice("anthropic", "big", true);

        // When
        var ask = ModelConfirmation.From(model, J("""{"warnings":[]}"""));

        // Then
        Assert.Equal("This switch needs confirmation before it applies.", ask.Message);
    }

    [Fact]
    public async Task Given_a_confirmation_for_one_model_When_another_is_picked_Then_no_token_rides_along_and_the_question_goes()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Answers["session.mutate"] = p => p["payload"]!["model"]!.GetValue<string>() == "big"
            ? J("""{"status":"confirmation_required","confirm":"tok-1"}""") : J("""{"revision":7}""");
        await session.SwitchModelAsync(new ModelChoice("anthropic", "big", true));

        // When
        await session.SwitchModelAsync(new ModelChoice("anthropic", "small", true));

        // Then
        Assert.Null(rpc.Last("session.mutate")["payload"]!["confirm"]);
        Assert.Null(session.ModelConfirm);
    }

    [Fact]
    public async Task Given_a_revision_from_the_snapshot_and_later_frames_When_switching_Then_the_newest_one_is_expected()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(new GatewayEvent("session.info", "s1", J("""{"revision":9}"""), new JsonObject { ["seq"] = 41 }));
        session.HandleEvent(new GatewayEvent("session.updated", "s1", J("""{"revision":11}"""), new JsonObject { ["seq"] = 42 }));
        session.HandleEvent(new GatewayEvent("session.info", "s1", J("""{"revision":10}"""), new JsonObject { ["seq"] = 43 }));

        // When
        await session.SwitchModelAsync(new ModelChoice("anthropic", "claude-sonnet-5-5", true));

        // Then
        Assert.Equal(11L, rpc.Last("session.mutate")["expected_revision"]!.GetValue<long>());
    }

    [Fact]
    public async Task Given_an_open_chat_When_an_effort_is_picked_Then_config_set_writes_it_for_this_chat_only()
    {
        // Given
        var (rpc, session) = await OpenAsync();

        // When
        await session.SetEffortAsync("high");

        // Then
        var sent = rpc.Last("config.set");
        Assert.Equal(("reasoning", "high", "session"), (sent["key"]!.GetValue<string>(), sent["value"]!.GetValue<string>(), sent["scope"]!.GetValue<string>()));
        Assert.Equal(("high", (string?)null), (session.Effort, session.EffortWire));
    }

    [Fact]
    public async Task Given_the_gateway_refuses_an_effort_When_picked_Then_the_old_level_comes_back()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Failures["config.set"] = new GatewayRpcException("config.set", 4001, "invalid_params", null);

        // When
        await session.SetEffortAsync("ultra");

        // Then
        Assert.Equal(("medium", "medium"), (session.Effort, session.EffortWire));
        Assert.Contains("invalid_params", session.Error);
    }

    [Fact]
    public async Task Given_a_new_chat_When_model_and_effort_are_picked_before_its_first_message_Then_they_apply_once_it_exists()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.create"] = _ => FakeRpc.Snapshot("new-1", lastSeq: 0, generation: 0);
        var session = new ChatSession(rpc, "default", null, true);
        await session.SwitchModelAsync(new ModelChoice("gpubox", "qwen3.8-27b", true));
        await session.SetEffortAsync("low");
        var before = rpc.Calls.Count;

        // When
        await session.SendAsync("hello");

        // Then
        Assert.Equal(0, before);
        Assert.Equal(["session.create", "session.mutate", "config.set", "prompt.submit"], rpc.Calls.Select(c => c.Method).Where(m => m != "config.get"));
        Assert.Equal("new-1", rpc.Last("config.set")["session_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Given_the_gateway_cannot_list_models_When_asked_Then_there_is_no_catalog_and_the_chat_says_why()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Failures["model.options"] = new GatewayRpcException("model.options", 4003, "permission_denied", null);

        // When
        var catalog = await session.LoadModelsAsync();

        // Then
        Assert.Null(catalog);
        Assert.Contains("permission_denied", session.Error);
    }
}

public class ModelPickerProfileTests
{
    [Fact]
    public async Task Given_a_chat_in_a_sibling_profile_When_switching_model_Then_the_mutation_names_that_profile()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null, "q", "a");
        var session = new ChatSession(rpc, "coder", "s1", false);
        await session.OpenAsync();

        // When
        await session.SwitchModelAsync(new ModelChoice("anthropic", "claude-sonnet-5-5", true));

        // Then
        Assert.Equal("coder", rpc.Last("session.mutate")["profile"]!.GetValue<string>());
    }
}
