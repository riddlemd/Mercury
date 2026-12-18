using System.Text.Json.Nodes;
using Mercury.Core.Agents;
using Mercury.Core.Gateway;
using Mercury.Core.Settings;

namespace Mercury.Tests;

public class AgentSetupParseTests
{
    [Fact]
    public void Given_archived_rows_When_parsed_Then_each_keeps_its_title_time_and_length()
    {
        // Given
        var body = JsonNode.Parse("""
            {"sessions":[{"id":"a","title":"Plan","last_active":1767225600,"message_count":4},
                         {"id":"b","title":" ","preview":"hello there","started_at":1767225000},
                         {"id":"c"},{"title":"no id"}]}
            """);

        // When
        var rows = AgentParse.Archived(body);

        // Then
        Assert.Equal(["a", "b", "c"], rows.Select(r => r.Id));
        Assert.Equal(("Plan", 4, DateTimeOffset.FromUnixTimeSeconds(1767225600)), (rows[0].Title, rows[0].Messages, rows[0].LastActive!.Value));
        Assert.Equal(("hello there", DateTimeOffset.FromUnixTimeSeconds(1767225000)), (rows[1].Title, rows[1].LastActive!.Value));
        Assert.Equal(("Untitled chat", (DateTimeOffset?)null, 0), (rows[2].Title, rows[2].LastActive, rows[2].Messages));
    }

    [Fact]
    public void Given_the_env_route_When_parsed_Then_provider_keys_come_first_by_provider_and_no_value_is_read()
    {
        // Given
        var body = JsonNode.Parse("""
            {"ZED_KEY":{"is_set":true,"redacted_value":"…9f2a","category":"custom","is_password":true},
             "OPENROUTER_API_KEY":{"is_set":false,"description":"OpenRouter","category":"provider","provider":"openrouter","provider_label":"OpenRouter","is_password":true,"url":"https://x"},
             "ANTHROPIC_API_KEY":{"is_set":true,"redacted_value":"…abcd","category":"provider","provider_label":"Anthropic","advanced":false},
             "TELEGRAM_BOT_TOKEN":{"is_set":true,"category":"messaging","channel_managed":true},
             "broken":"x"}
            """);

        // When
        var keys = AgentParse.EnvKeys(body);

        // Then
        Assert.Equal(["ANTHROPIC_API_KEY", "OPENROUTER_API_KEY", "TELEGRAM_BOT_TOKEN", "ZED_KEY"], keys.Select(k => k.Key));
        Assert.Equal(new EnvKey("OPENROUTER_API_KEY", "OpenRouter", "https://x", "provider", true, false, null, "openrouter", "OpenRouter", false, false), keys[1]);
        Assert.True(keys[2].ChannelManaged);
        Assert.Equal("…9f2a", keys[3].Redacted);
    }

    [Fact]
    public void Given_oauth_providers_When_parsed_Then_sign_in_state_and_whether_it_can_be_undone_are_read()
    {
        // Given
        var body = JsonNode.Parse("""
            {"providers":[{"id":"nous","name":"Nous Portal","flow":"device_code","status":{"logged_in":true,"source_label":"Hermes"},"disconnectable":true},
                          {"id":"claude-code","name":"Claude Code","flow":"external","status":{"logged_in":true,"source":"cli"},"disconnectable":false,"disconnect_hint":"Run its CLI to sign out."},
                          {"id":"codex","name":"Codex","flow":"device_code","status":{}},{"name":"no id"}]}
            """);

        // When
        var p = AgentParse.OAuthProviders(body);

        // Then
        Assert.Equal(new OAuthProvider("nous", "Nous Portal", "device_code", true, "Hermes", true, null), p[0]);
        Assert.Equal(new OAuthProvider("claude-code", "Claude Code", "external", true, "cli", false, "Run its CLI to sign out."), p[1]);
        Assert.Equal(new OAuthProvider("codex", "Codex", "device_code", false, null, true, null), p[2]);
        Assert.Equal(3, p.Count);
    }

    [Fact]
    public void Given_a_started_sign_in_When_parsed_Then_the_page_code_and_pace_are_read()
    {
        // Given / When
        var device = AgentParse.OAuthStarted(JsonNode.Parse("""{"session_id":"s1","flow":"device_code","user_code":"AB-12","verification_url":"https://v","poll_interval":5,"expires_in":900}"""));
        var pkce = AgentParse.OAuthStarted(JsonNode.Parse("""{"session_id":"s2","flow":"pkce","auth_url":"https://a","verification_url":"https://v","poll_interval":0}"""));

        // Then
        Assert.Equal(new OAuthStart("s1", "device_code", "https://v", "AB-12", 5, 900), device);
        Assert.Equal(new OAuthStart("s2", "pkce", "https://a", null, 1, 600), pkce);
        Assert.Throws<GatewayRpcException>(() => AgentParse.OAuthStarted(JsonNode.Parse("""{"flow":"pkce"}""")));
    }

    [Theory]
    [InlineData("""{"status":"pending"}""", "pending", null, null)]
    [InlineData("""{"status":"error","error_message":"denied","error":"x"}""", "error", "denied", null)]
    [InlineData("""{"status":"error","error":"x"}""", "error", "x", null)]
    [InlineData("""{"status":"pending","auth_url":"https://cli"}""", "pending", null, "https://cli")]
    [InlineData("""{}""", "pending", null, null)]
    public void Given_a_poll_answer_When_parsed_Then_its_status_reason_and_page_are_read(string json, string status, string? error, string? url)
    {
        // Given / When / Then
        Assert.Equal(new OAuthPoll(status, error, url), AgentParse.OAuthPolled(JsonNode.Parse(json)));
    }

    [Theory]
    [InlineData("pending", null, null)]
    [InlineData("approved", null, "")]
    [InlineData("expired", null, "The sign-in timed out. Try again.")]
    [InlineData("cancelled", null, "The sign-in was cancelled.")]
    [InlineData("error", "denied", "Couldn't sign in: denied")]
    [InlineData("error", null, "Couldn't sign in.")]
    public void Given_a_poll_When_read_Then_it_is_waiting_done_or_ended_with_a_reason(string status, string? error, string? outcome)
    {
        // Given / When / Then
        Assert.Equal(outcome, OAuthFlow.Finished(new OAuthPoll(status, error, null)));
    }

    [Fact]
    public void Given_mcp_servers_When_parsed_Then_each_keeps_its_switch_target_and_origin()
    {
        // Given
        var body = JsonNode.Parse("""
            {"servers":[{"name":"docs","url":"https://d/mcp","transport":"http","enabled":false},
                        {"name":"fs","command":"npx","args":["-y","fs"]},
                        {"name":"bundled","command":"x","source":"plugin","description":"From a plugin"},
                        {"name":"other","command":"y","plugin":"p"},{"url":"no name"}]}
            """);

        // When
        var s = AgentParse.McpServers(body);

        // Then
        Assert.Equal(new McpServer("docs", false, "http", "https://d/mcp", null, null, false), s[0]);
        Assert.Equal(new McpServer("fs", true, "stdio", null, "npx", null, false), s[1]);
        Assert.Equal((true, "From a plugin"), (s[2].FromPlugin, s[2].Description));
        Assert.True(s[3].FromPlugin);
        Assert.Equal(4, s.Count);
    }

    [Fact]
    public void Given_a_toolset_setup_When_parsed_Then_each_provider_keeps_its_keys_and_state()
    {
        // Given
        var body = JsonNode.Parse("""
            {"providers":[{"name":"Firecrawl","tag":"paid","is_active":true,"status":"ready","env_vars":[{"key":"FIRECRAWL_API_KEY","prompt":"API key","url":"https://f","is_set":true},{"prompt":"no key"}]},
                          {"name":"Tavily","badge":"free tier","env_vars":[{"key":"TAVILY_API_KEY"}]},{"tag":"no name"}]}
            """);

        // When
        var p = AgentParse.ToolsetSetup(body);

        // Then
        Assert.Equal(2, p.Count);
        Assert.Equal(("Firecrawl", "paid", true, "ready"), (p[0].Name, p[0].Tag, p[0].Active, p[0].Status));
        Assert.Equal(new KeyField("FIRECRAWL_API_KEY", "API key", "https://f", true), Assert.Single(p[0].Keys));
        Assert.Equal(("free tier", false, ""), (p[1].Tag, p[1].Active, p[1].Status));
        Assert.Equal(new KeyField("TAVILY_API_KEY", "TAVILY_API_KEY", null, false), Assert.Single(p[1].Keys));
    }

    [Fact]
    public void Given_vault_answers_When_parsed_Then_sources_and_logins_carry_metadata_only()
    {
        // Given
        var sources = JsonNode.Parse("""
            {"sources":[{"name":"local","display_name":"Hermes vault","enabled":true,"needs_unlock":false,"unlocked":true,"installed":true},
                        {"name":"bitwarden","display_name":"Bitwarden","enabled":true,"needs_unlock":true,"unlocked":false},{"display_name":"no name"}]}
            """);
        var items = JsonNode.Parse("""
            {"items":[{"id":"1","kind":"login","label":"Mail","origin":"https://mail.example","identifier":"me@example.com","backend":"local"},
                      {"id":"2","origin":"https://shop.example"},{"label":"no id"}]}
            """);

        // When
        var s = AgentParse.VaultSources(sources);
        var i = AgentParse.VaultItems(items);

        // Then
        Assert.Equal([new VaultSource("local", "Hermes vault", true, false, true, true), new VaultSource("bitwarden", "Bitwarden", true, true, false, true)], s);
        Assert.Equal(new VaultItem("1", "login", "Mail", "https://mail.example", "me@example.com", "local"), i[0]);
        Assert.Equal(new VaultItem("2", "login", "https://shop.example", "https://shop.example", null, "local"), i[1]);
        Assert.Equal(2, i.Count);
    }

    [Fact]
    public void Given_a_chat_app_with_setup_fields_When_parsed_Then_each_field_says_if_it_is_required_set_and_secret()
    {
        // Given
        var body = JsonNode.Parse("""
            {"platforms":[{"id":"telegram","name":"Telegram","enabled":false,"configured":false,"env_vars":[
              {"key":"TELEGRAM_BOT_TOKEN","prompt":"Bot token","description":"From BotFather","required":true,"is_set":true,"is_password":true,"redacted_value":"…x9"},
              {"key":"TELEGRAM_ALLOWED_USERS","required":false,"is_set":false},{"prompt":"no key"}]}]}
            """);

        // When
        var app = Assert.Single(AgentParse.ChatApps(body));

        // Then
        Assert.Equal([new AppField("TELEGRAM_BOT_TOKEN", "Bot token", "From BotFather", true, true, true, "…x9"),
            new AppField("TELEGRAM_ALLOWED_USERS", "TELEGRAM_ALLOWED_USERS", "", false, false, false, null)], app.Fields);
    }

    [Fact]
    public void Given_a_model_catalog_and_a_config_When_parsed_Then_a_providers_endpoint_and_the_browser_consent_are_read()
    {
        // Given / When
        var providers = AgentParse.ModelOptions(JsonNode.Parse("""{"providers":[{"slug":"local","name":"Local","models":["m"],"api_url":"http://127.0.0.1:8080/v1"},{"slug":"or","models":[],"api_url":" "}]}"""));
        var on = AgentParse.Settings(JsonNode.Parse("""{"browser":{"use_real_profile":true}}"""));
        var odd = AgentParse.Settings(JsonNode.Parse("""{"browser":{"use_real_profile":"yes"}}"""));

        // Then
        Assert.Equal(("http://127.0.0.1:8080/v1", (string?)null), (providers[0].ApiUrl, providers[1].ApiUrl));
        Assert.Equal((true, false), (on.UseRealProfile, odd.UseRealProfile));
    }

    [Theory]
    [InlineData("", "", true, "Auto")]
    [InlineData("auto", "x", true, "Auto")]
    [InlineData("main", "x", true, "Auto")]
    [InlineData("openrouter", "", true, "Auto")]
    [InlineData("openrouter", "small", false, "small · openrouter")]
    public void Given_an_auxiliary_route_When_shown_Then_an_unpinned_one_reads_auto(string provider, string model, bool auto, string text)
    {
        // Given / When
        var route = new AuxRoute(provider, model);

        // Then
        Assert.Equal((auto, text), (route.IsAuto, route.Text));
    }

    [Theory]
    [InlineData("OPENAI_API_KEY", true)]
    [InlineData("_X1", true)]
    [InlineData("1ABC", false)]
    [InlineData("lower", false)]
    [InlineData("A-B", false)]
    [InlineData("", false)]
    public void Given_a_typed_key_name_When_checked_Then_only_an_environment_name_passes(string name, bool valid)
    {
        // Given / When / Then
        Assert.Equal(valid, EnvNames.Valid(name));
    }

    [Fact]
    public void Given_keys_When_listed_Then_provider_and_saved_custom_keys_show_by_default_and_chat_app_keys_never()
    {
        // Given
        EnvKey K(string key, string category, bool set = false, string label = "", bool channel = false, string description = "") =>
            new(key, description, null, category, true, set, null, "", label, false, channel);
        var keys = new[]
        {
            K("ANTHROPIC_API_KEY", "provider", label: "Claude"), K("FIRECRAWL_API_KEY", "tool", description: "Web search"),
            K("MINE", "custom", set: true), K("UNSET_CUSTOM", "custom"), K("TELEGRAM_BOT_TOKEN", "messaging", set: true, channel: true),
        };

        // When
        var plain = EnvNames.Shown(keys, all: false, "").Select(k => k.Key);
        var all = EnvNames.Shown(keys, all: true, "").Select(k => k.Key);
        var byLabel = EnvNames.Shown(keys, all: true, " claude ").Select(k => k.Key);
        var byText = EnvNames.Shown(keys, all: true, "web").Select(k => k.Key);

        // Then
        Assert.Equal(["ANTHROPIC_API_KEY", "MINE"], plain);
        Assert.Equal(["ANTHROPIC_API_KEY", "FIRECRAWL_API_KEY", "MINE", "UNSET_CUSTOM"], all);
        Assert.Equal(["ANTHROPIC_API_KEY"], byLabel);
        Assert.Equal(["FIRECRAWL_API_KEY"], byText);
        Assert.Equal(["MINE"], EnvNames.Shown(keys, all: false, "min").Select(k => k.Key));
    }
}

public class AgentSetupClientTests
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

    private sealed class Rpc : IGatewayRpc
    {
        public readonly List<(string Method, string Params)> Calls = [];
        public JsonNode? Answer = new JsonObject();

        public Task<JsonNode?> RequestAsync(string method, JsonObject? parameters = null, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            Calls.Add((method, parameters?.ToJsonString() ?? ""));
            return Task.FromResult(Answer);
        }
    }

    private const string Profiles = """{"profiles":[{"name":"default","path":"/h","is_default":true},{"name":"coder","path":"/h/profiles/coder","is_default":false}]}""";

    private static async Task<(AgentsClient Client, Rest Http, Rpc Rpc)> MakeAsync(Func<string, string, JsonNode?>? answer = null)
    {
        var rest = new Rest();
        rest.Answer = (m, p) => p == "/api/profiles" ? JsonNode.Parse(Profiles) : answer?.Invoke(m, p) ?? new JsonObject();
        var rpc = new Rpc();
        var client = new AgentsClient(rest, rpc, local: true);
        await client.ListAsync();
        return (client, rest, rpc);
    }

    [Fact]
    public async Task Given_a_compression_pick_When_set_Then_the_auxiliary_slot_is_written_with_the_providers_endpoint()
    {
        // Given
        var (client, rest, _) = await MakeAsync();

        // When
        var change = await client.SetAuxiliaryModelAsync("coder", "compression", "local", "m", "http://127.0.0.1:8080/v1");
        await client.SetAuxiliaryModelAsync("coder", "compression", "auto", "", " ", confirmed: true);

        // Then
        Assert.Equal(new ModelChange(true, false, null), change);
        Assert.Equal(("POST", "/api/model/set?profile=coder", """{"scope":"auxiliary","task":"compression","provider":"local","model":"m","base_url":"http://127.0.0.1:8080/v1"}""", "/h/profiles/coder"), rest.Calls[^2]);
        Assert.Equal("""{"scope":"auxiliary","task":"compression","provider":"auto","model":"","confirm_expensive_model":true}""", rest.Calls[^1].Body);
    }

    [Fact]
    public async Task Given_an_expensive_compression_model_When_set_Then_the_warning_comes_back()
    {
        // Given
        var (client, _, _) = await MakeAsync((m, p) => m == "POST" ? JsonNode.Parse("""{"ok":false,"confirm_required":true,"confirm_message":"Costly."}""") : null);

        // When
        var change = await client.SetAuxiliaryModelAsync("coder", "compression", "or", "big", null);

        // Then
        Assert.Equal(new ModelChange(false, true, "Costly."), change);
    }

    [Fact]
    public async Task Given_a_long_archive_When_read_Then_pages_follow_until_a_short_one_and_repeats_drop()
    {
        // Given
        static JsonNode Page(int from, int count) => new JsonObject { ["sessions"] = new JsonArray([.. Enumerable.Range(from, count).Select(i => (JsonNode)new JsonObject { ["id"] = $"s{i}" })]) };
        var (client, rest, _) = await MakeAsync((_, p) => p.Contains("offset=0&", StringComparison.Ordinal) ? Page(0, 100) : p.Contains("offset=100&", StringComparison.Ordinal) ? Page(99, 30) : null);

        // When
        var chats = await client.ArchivedChatsAsync("coder");

        // Then
        Assert.Equal(129, chats.Count);
        Assert.Equal(("GET", "/api/sessions?limit=100&offset=100&archived=only&order=recent&profile=coder", "/h/profiles/coder"), (rest.Calls[^1].Method, rest.Calls[^1].Path, rest.Calls[^1].Home));
        Assert.Equal(3, rest.Calls.Count);
    }

    [Fact]
    public async Task Given_a_full_archive_When_read_Then_it_stops_at_the_cap()
    {
        // Given
        var n = 0;
        var (client, rest, _) = await MakeAsync((_, p) => p.StartsWith("/api/sessions", StringComparison.Ordinal)
            ? new JsonObject { ["sessions"] = new JsonArray([.. Enumerable.Range(0, 100).Select(_ => (JsonNode)new JsonObject { ["id"] = $"s{n++}" })]) }
            : null);

        // When
        var chats = await client.ArchivedChatsAsync("coder", max: 200);

        // Then
        Assert.Equal(200, chats.Count);
        Assert.Equal(3, rest.Calls.Count);
    }

    [Fact]
    public async Task Given_keys_and_sign_ins_When_managed_Then_each_calls_its_route_on_the_agents_ticket()
    {
        // Given
        var (client, rest, _) = await MakeAsync((m, p) => p.Contains("/start", StringComparison.Ordinal) ? JsonNode.Parse("""{"session_id":"s","flow":"pkce","auth_url":"https://a"}""")
            : p.Contains("/poll/", StringComparison.Ordinal) ? JsonNode.Parse("""{"status":"approved"}""") : null);

        // When
        await client.SetEnvAsync("coder", "OPENAI_API_KEY", "sk-test");
        await client.RemoveEnvAsync("coder", "OPENAI_API_KEY");
        var start = await client.StartOAuthAsync("coder", "codex");
        await client.SubmitOAuthAsync("coder", "codex", start.SessionId, " code ");
        var poll = await client.PollOAuthAsync("coder", "codex", "s");
        await client.CancelOAuthAsync("coder", "s");
        await client.SignOutAsync("coder", "nous");

        // Then
        Assert.Equal("approved", poll.Status);
        Assert.Equal(
        [
            ("PUT", "/api/env?profile=coder", """{"key":"OPENAI_API_KEY","value":"sk-test","profile":"coder"}"""),
            ("DELETE", "/api/env?profile=coder", """{"key":"OPENAI_API_KEY","profile":"coder"}"""),
            ("POST", "/api/providers/oauth/codex/start?profile=coder", "{}"),
            ("POST", "/api/providers/oauth/codex/submit?profile=coder", """{"session_id":"s","code":"code"}"""),
            ("GET", "/api/providers/oauth/codex/poll/s?profile=coder", null),
            ("DELETE", "/api/providers/oauth/sessions/s?profile=coder", null),
            ("DELETE", "/api/providers/oauth/nous?profile=coder", null),
        ], rest.Calls.Skip(1).Select(c => (c.Method, c.Path, c.Body)));
        Assert.All(rest.Calls.Skip(1), c => Assert.Equal("/h/profiles/coder", c.Home));
    }

    [Fact]
    public async Task Given_connected_apps_When_managed_Then_an_address_adds_an_http_server_and_a_command_a_stdio_one()
    {
        // Given
        var (client, rest, _) = await MakeAsync();

        // When
        await client.AddMcpAsync("coder", " docs ", " https://d.example/mcp ");
        await client.AddMcpAsync("coder", "fs", "npx  -y  @x/fs");
        await client.SetMcpEnabledAsync("coder", "docs", false);
        await client.RemoveMcpAsync("coder", "a b");

        // Then
        Assert.Equal(
        [
            ("POST", "/api/mcp/servers?profile=coder", """{"name":"docs","profile":"coder","url":"https://d.example/mcp"}"""),
            ("POST", "/api/mcp/servers?profile=coder", """{"name":"fs","profile":"coder","command":"npx","args":["-y","@x/fs"]}"""),
            ("PUT", "/api/mcp/servers/docs/enabled?profile=coder", """{"enabled":false,"profile":"coder"}"""),
            ("DELETE", "/api/mcp/servers/a%20b?profile=coder", null),
        ], rest.Calls.Skip(1).Select(c => (c.Method, c.Path, c.Body)));
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("ftp://x")]
    public async Task Given_no_address_or_command_When_an_app_is_added_Then_it_is_refused_or_read_as_a_command(string target)
    {
        // Given
        var (client, rest, _) = await MakeAsync();

        // When
        var thrown = await Record.ExceptionAsync(() => client.AddMcpAsync("coder", "x", target));

        // Then
        if (target.Trim().Length == 0)
        {
            Assert.IsType<SettingInputException>(thrown);
            Assert.Single(rest.Calls);
        }
        else Assert.Equal("""{"name":"x","profile":"coder","command":"ftp://x","args":[]}""", rest.Calls[^1].Body);
    }

    [Fact]
    public async Task Given_a_toolset_and_a_chat_app_When_set_up_Then_provider_keys_and_switches_go_to_their_routes()
    {
        // Given
        var (client, rest, _) = await MakeAsync();

        // When
        await client.ToolsetSetupAsync("coder", "web");
        await client.SetToolsetProviderAsync("coder", "web", "Firecrawl");
        await client.SetToolsetEnvAsync("coder", "web", new Dictionary<string, string> { ["FIRECRAWL_API_KEY"] = "fc" });
        await client.SetChatAppAsync("coder", "telegram", true);
        await client.SetChatAppAsync("coder", "telegram", null, new Dictionary<string, string> { ["TELEGRAM_BOT_TOKEN"] = "t" }, ["TELEGRAM_ALLOWED_USERS"]);
        await client.SetChatAppAsync("coder", "telegram", null, new Dictionary<string, string>(), []);

        // Then
        Assert.Equal(
        [
            ("GET", "/api/tools/toolsets/web/config?profile=coder", null),
            ("PUT", "/api/tools/toolsets/web/provider?profile=coder", """{"provider":"Firecrawl","profile":"coder"}"""),
            ("PUT", "/api/tools/toolsets/web/env?profile=coder", """{"env":{"FIRECRAWL_API_KEY":"fc"},"profile":"coder"}"""),
            ("PUT", "/api/messaging/platforms/telegram?profile=coder", """{"profile":"coder","enabled":true}"""),
            ("PUT", "/api/messaging/platforms/telegram?profile=coder", """{"profile":"coder","env":{"TELEGRAM_BOT_TOKEN":"t"},"clear_env":["TELEGRAM_ALLOWED_USERS"]}"""),
            ("PUT", "/api/messaging/platforms/telegram?profile=coder", """{"profile":"coder"}"""),
        ], rest.Calls.Skip(1).Select(c => (c.Method, c.Path, c.Body)));
    }

    [Fact]
    public async Task Given_website_logins_When_managed_Then_each_vault_method_names_the_agent()
    {
        // Given
        var (client, _, rpc) = await MakeAsync();

        // When
        await client.VaultSourcesAsync("coder");
        await client.VaultItemsAsync("coder");
        await client.SetVaultSourceAsync("coder", "bitwarden", true);
        await client.UnlockVaultAsync("coder", "bitwarden", "pw");
        await client.LockVaultAsync("coder", "bitwarden");
        await client.AddVaultLoginAsync("coder", " Mail ", " mail.example ", " me@example.com ", "pw");
        await client.AddVaultLoginAsync("coder", "Shop", "http://shop.example/", "me", "pw");
        await client.RemoveVaultItemAsync("coder", "1");

        // Then
        Assert.Equal(
        [
            ("vault.sources", """{"profile":"coder"}"""),
            ("vault.list", """{"profile":"coder"}"""),
            ("vault.source.set", """{"name":"bitwarden","enabled":true,"profile":"coder"}"""),
            ("vault.unlock", """{"name":"bitwarden","password":"pw","profile":"coder"}"""),
            ("vault.lock", """{"name":"bitwarden","profile":"coder"}"""),
            ("vault.add", """{"kind":"login","label":"Mail","origin":"https://mail.example","secret":{"identifier_type":"email","identifier":"me@example.com","password":"pw"},"profile":"coder"}"""),
            ("vault.add", """{"kind":"login","label":"Shop","origin":"http://shop.example","secret":{"identifier_type":"username","identifier":"me","password":"pw"},"profile":"coder"}"""),
            ("vault.remove", """{"id":"1","profile":"coder"}"""),
        ], rpc.Calls);
    }

    [Fact]
    public async Task Given_an_agent_When_its_lists_are_read_Then_each_route_is_asked_on_its_ticket()
    {
        // Given
        var (client, rest, _) = await MakeAsync();

        // When
        await client.EnvKeysAsync("coder");
        await client.OAuthProvidersAsync("coder");
        await client.McpServersAsync("coder");

        // Then
        Assert.Equal(["/api/env?profile=coder", "/api/providers/oauth?profile=coder", "/api/mcp/servers?profile=coder"], rest.Calls.Skip(1).Select(c => c.Path));
        Assert.All(rest.Calls.Skip(1), c => Assert.Equal(("GET", "/h/profiles/coder"), (c.Method, c.Home)));
    }
}
