using System.Text.Json.Nodes;
using Mercury.Core.Gateway.Health;
using Mercury.Core.Groups.Store;

namespace Mercury.Tests;

public class ServeSettingsTests
{
    [Fact]
    public void Given_a_plain_http_connection_to_a_network_address_When_mapped_Then_serve_binds_that_host_and_port_waits_for_it_and_uses_the_token_file()
    {
        // Given
        var url = new Uri("http://10.0.0.5:9119");
        // When
        var offer = ServeSettings.ForConnection(url, hasProxyHeaders: false);
        // Then
        Assert.Null(offer.WhyNot);
        Assert.Equal(new ServeSettings(true, "10.0.0.5", 9119, true, "mercury/serve.token"), offer.Settings);
    }

    [Fact]
    public void Given_a_loopback_connection_When_mapped_Then_serve_does_not_wait_for_the_address()
    {
        // Given / When
        var v4 = ServeSettings.ForConnection(new Uri("http://127.0.0.1:9120"), false).Settings;
        var v6 = ServeSettings.ForConnection(new Uri("http://[::1]:9121/"), false).Settings;
        var name = ServeSettings.ForConnection(new Uri("http://localhost:9122"), false).Settings;
        // Then
        Assert.Equal(("127.0.0.1", 9120, false), (v4!.Host, v4.Port, v4.WaitForAddress));
        Assert.Equal(("::1", 9121, false), (v6!.Host, v6.Port, v6.WaitForAddress));
        Assert.Equal(("localhost", 9122, false), (name!.Host, name.Port, name.WaitForAddress));
    }

    [Fact]
    public void Given_a_name_When_mapped_Then_it_is_kept_and_waited_for()
    {
        // Given / When
        var s = ServeSettings.ForConnection(new Uri("http://studio.example:9119"), false).Settings;
        // Then
        Assert.Equal(("studio.example", true), (s!.Host, s.WaitForAddress));
    }

    [Theory]
    [InlineData("https://studio.example", false, "https")]
    [InlineData("http://studio.example:9119/hermes", false, "path")]
    [InlineData("http://studio.example:9119", true, "proxy")]
    public void Given_a_connection_that_goes_through_something_in_front_of_serve_When_mapped_Then_there_is_no_offer_and_the_reason_says_why(string url, bool headers, string word)
    {
        // Given / When
        var offer = ServeSettings.ForConnection(new Uri(url), headers);
        // Then
        Assert.Null(offer.Settings);
        Assert.Contains(word, offer.WhyNot, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Given_settings_When_written_Then_the_file_has_the_plugins_keys_and_never_a_token()
    {
        // Given
        var s = new ServeSettings(true, "10.0.0.5", 9119, true, "mercury/serve.token");
        // When
        var json = JsonNode.Parse(s.ToJson())!.AsObject();
        // Then
        Assert.Equal(["version", "enabled", "host", "port", "wait_for_address", "token_file"], json.Select(p => p.Key).ToArray());
        Assert.Equal(1, (int)json["version"]!);
        Assert.True((bool)json["enabled"]!);
        Assert.Equal("10.0.0.5", (string)json["host"]!);
        Assert.Equal(9119, (int)json["port"]!);
        Assert.True((bool)json["wait_for_address"]!);
        Assert.Equal("mercury/serve.token", (string)json["token_file"]!);
    }

    [Fact]
    public void Given_no_token_file_When_written_Then_the_key_is_left_out()
    {
        // Given / When
        var json = JsonNode.Parse(new ServeSettings(false, "127.0.0.1", 9119, false, null).ToJson())!.AsObject();
        // Then
        Assert.False(json.ContainsKey("token_file"));
    }

    [Fact]
    public void Given_written_settings_When_parsed_back_Then_they_round_trip()
    {
        // Given
        var s = new ServeSettings(false, "studio.example", 9200, true, "mercury/serve.token");
        // When / Then
        Assert.Equal(s, ServeSettings.Parse(s.ToJson()));
    }

    [Fact]
    public void Given_a_file_without_wait_for_address_When_parsed_Then_it_does_not_wait()
    {
        // Given / When
        var s = ServeSettings.Parse("""{"version":1,"enabled":true,"host":"10.0.0.5","port":9119}""");
        // Then
        Assert.False(s!.WaitForAddress);
        Assert.Null(s.TokenFile);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("""{"version":2,"enabled":true,"host":"a","port":1}""")]
    [InlineData("""{"version":1,"enabled":true,"port":1}""")]
    [InlineData("""{"version":1,"enabled":true,"host":"a","port":"1"}""")]
    [InlineData("""{"version":1,"enabled":"yes","host":"a","port":1}""")]
    public void Given_a_file_Mercury_did_not_write_When_parsed_Then_it_reads_as_none(string? text)
    {
        // Given / When / Then
        Assert.Null(ServeSettings.Parse(text));
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.9.9.9", true)]
    [InlineData("::1", true)]
    [InlineData("[::1]", true)]
    [InlineData("localhost", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("10.0.0.5", false)]
    [InlineData("studio.example", false)]
    public void Given_a_host_When_checked_Then_only_loopback_counts(string host, bool loopback)
    {
        // Given / When / Then
        Assert.Equal(loopback, ServeSettings.IsLoopback(host));
    }
}

public class ServeStatusTests
{
    private const string GaveUp = """
        {"version":1,"state":"gave-up","keeper_pid":10,"serve_pid":null,"host":"10.0.0.5","port":9119,"last_exit":78,
         "last_error":"serve exited quickly 6 times in a row (last: exit 78)","next_try_in":null,"updated_at":"2026-12-31T10:00:00Z"}
        """;

    [Fact]
    public void Given_the_plugins_status_file_When_parsed_Then_every_field_is_read()
    {
        // Given / When
        var s = ServeStatus.Parse(GaveUp)!;
        // Then
        Assert.Equal(("gave-up", 10, (int?)null, 78), (s.State, s.KeeperPid, s.ServePid, s.LastExit));
        Assert.Equal("serve exited quickly 6 times in a row (last: exit 78)", s.LastError);
        Assert.Equal(new DateTimeOffset(2026, 12, 31, 10, 0, 0, TimeSpan.Zero), s.UpdatedAt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("nope")]
    [InlineData("""{"version":1}""")]
    [InlineData("""{"version":3,"state":"managed"}""")]
    public void Given_no_usable_status_When_parsed_Then_none(string? text)
    {
        // Given / When / Then
        Assert.Null(ServeStatus.Parse(text));
    }

    private static ServeKeeperFacts On(string? status) =>
        new(new ServeSettings(true, "10.0.0.5", 9119, true, "mercury/serve.token"), ServeStatus.Parse(status));

    [Fact]
    public void Given_each_state_When_shown_Then_the_line_says_it_in_plain_words()
    {
        // Given / When / Then
        Assert.Equal("Off", new ServeKeeperFacts(null, null).Line);
        Assert.Equal("Off", new ServeKeeperFacts(new ServeSettings(false, "h", 1, false, null), ServeStatus.Parse("""{"version":1,"state":"managed"}""")).Line);
        Assert.Equal("On · waiting for the machine to pick it up", On(null).Line);
        Assert.Equal("On · running", On("""{"version":1,"state":"managed","serve_pid":5}""").Line);
        Assert.Equal("On · restarting in 20 s (exit 1)", On("""{"version":1,"state":"restarting","next_try_in":20,"last_error":"exit 1"}""").Line);
        Assert.Equal("On · waiting for 10.0.0.5 to come up", On("""{"version":1,"state":"waiting"}""").Line);
        Assert.Equal("On · managed by something else", On("""{"version":1,"state":"external","serve_pid":7}""").Line);
        Assert.Equal("On · gave up: serve exited quickly 6 times in a row (last: exit 78)", On(GaveUp).Line);
        Assert.Equal("On · not needed: the gateway serves this address itself", On("""{"version":1,"state":"moved-to-webapp"}""").Line);
        Assert.Equal("On · waiting for the move to the gateway's Webapp to finish", On("""{"version":1,"state":"moving-to-webapp"}""").Line);
    }

    [Fact]
    public void Given_a_keeper_that_found_its_address_moved_When_its_status_is_parsed_Then_the_note_is_read_and_it_counts_as_moved_only_while_on()
    {
        // Given
        const string moved = """{"version":1,"state":"moved-to-webapp","note":"the gateway's Webapp listener serves 10.0.0.5:9119"}""";
        // When
        var facts = On(moved);
        // Then
        Assert.Equal("the gateway's Webapp listener serves 10.0.0.5:9119", facts.Status!.Note);
        Assert.True(facts.Moved);
        Assert.False(facts.GaveUp);
        Assert.False(new ServeKeeperFacts(new ServeSettings(false, "h", 1, false, null), ServeStatus.Parse(moved)).Moved);
    }

    [Fact]
    public void Given_the_status_When_flags_are_read_Then_gave_up_and_external_count_only_while_on()
    {
        // Given / When / Then
        Assert.True(On(GaveUp).GaveUp);
        Assert.False(On(GaveUp).External);
        Assert.True(On("""{"version":1,"state":"external"}""").External);
        Assert.False(new ServeKeeperFacts(new ServeSettings(false, "h", 1, false, null), ServeStatus.Parse("""{"version":1,"state":"external"}""")).External);
        Assert.False(new ServeKeeperFacts(new ServeSettings(false, "h", 1, false, null), ServeStatus.Parse(GaveUp)).GaveUp);
        Assert.True(On(null).On);
        Assert.False(new ServeKeeperFacts(null, ServeStatus.Parse(GaveUp)).On);
    }
}

public class ServeKeeperFilesTests
{
    private static MemoryMachineFiles Machine() => new("/h");

    [Fact]
    public async Task Given_a_machine_When_turned_on_with_a_token_Then_the_settings_name_the_token_file_and_the_token_lives_only_there()
    {
        // Given
        var files = Machine();
        var settings = ServeSettings.ForConnection(new Uri("http://10.0.0.5:9119"), false).Settings!;
        // When
        await ServeKeeperFiles.TurnOnAsync(files, settings, "tok-123");
        // Then
        var json = await files.ReadTextAsync("/h/mercury/serve.json");
        Assert.Equal(settings, ServeSettings.Parse(json));
        Assert.DoesNotContain("tok-123", json);
        Assert.Equal("tok-123", await files.ReadTextAsync("/h/mercury/serve.token"));
        Assert.Equal(["/h/mercury/serve.token", "/h/mercury/serve.json"], files.Writes);
    }

    [Fact]
    public async Task Given_no_token_When_turned_on_Then_no_token_file_is_written_or_named()
    {
        // Given
        var files = Machine();
        // When
        await ServeKeeperFiles.TurnOnAsync(files, new ServeSettings(true, "127.0.0.1", 9119, false, "mercury/serve.token"), null);
        // Then
        Assert.Null(ServeSettings.Parse(await files.ReadTextAsync("/h/mercury/serve.json"))!.TokenFile);
        Assert.Null(await files.ReadTextAsync("/h/mercury/serve.token"));
    }

    [Fact]
    public async Task Given_the_keeper_is_on_When_turned_off_Then_only_enabled_changes_and_the_token_file_stays()
    {
        // Given
        var files = Machine();
        var on = new ServeSettings(true, "10.0.0.5", 9119, true, "mercury/serve.token");
        await ServeKeeperFiles.TurnOnAsync(files, on, "tok-123");
        // When
        await ServeKeeperFiles.TurnOffAsync(files);
        // Then
        Assert.Equal(on with { Enabled = false }, ServeSettings.Parse(await files.ReadTextAsync("/h/mercury/serve.json")));
        Assert.Equal("tok-123", await files.ReadTextAsync("/h/mercury/serve.token"));
    }

    [Fact]
    public async Task Given_no_settings_When_turned_off_Then_nothing_is_written()
    {
        // Given
        var files = Machine();
        // When
        await ServeKeeperFiles.TurnOffAsync(files);
        // Then
        Assert.Empty(files.Writes);
    }

    [Fact]
    public async Task Given_settings_and_a_status_on_the_machine_When_read_Then_both_come_back()
    {
        // Given
        var files = Machine();
        await files.MkdirAsync("/h/mercury");
        await files.WriteTextAsync("/h/mercury/serve.json", new ServeSettings(true, "10.0.0.5", 9119, true, null).ToJson());
        await files.WriteTextAsync("/h/mercury/serve-status.json", """{"version":1,"state":"external","serve_pid":7}""");
        // When
        var facts = await ServeKeeperFiles.ReadAsync(files);
        // Then
        Assert.True(facts.On);
        Assert.Equal(("external", 7), (facts.Status!.State, facts.Status.ServePid));
    }

    [Fact]
    public async Task Given_an_empty_machine_When_read_Then_the_keeper_reads_as_off()
    {
        // Given / When
        var facts = await ServeKeeperFiles.ReadAsync(Machine());
        // Then
        Assert.Equal(new ServeKeeperFacts(null, null), facts);
    }
}

public class HostServeRecordTests
{
    [Fact]
    public void Given_hermes_host_record_When_parsed_Then_the_bind_and_fingerprint_are_read()
    {
        // Given
        const string json = """{"role":"serve","pid":5,"host":"10.0.0.5","port":9119,"tokenFingerprint":"abcd"}""";
        // When
        var r = HostServeRecord.Parse(json)!;
        // Then
        Assert.Equal(("10.0.0.5", 9119, "abcd"), (r.Host, r.Port, r.TokenFingerprint));
        Assert.True(r.IsNetworkBind);
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("localhost", false)]
    [InlineData("", false)]
    [InlineData("0.0.0.0", true)]
    [InlineData("10.0.0.5", true)]
    public void Given_a_bind_When_checked_Then_only_a_non_loopback_bind_is_reached_by_other_machines(string host, bool network)
    {
        // Given / When / Then
        Assert.Equal(network, new HostServeRecord(host, 9119, null).IsNetworkBind);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{")]
    [InlineData("""{"role":"gateway","host":"10.0.0.5","port":9119}""")]
    [InlineData("""{"role":"serve","host":"10.0.0.5"}""")]
    public void Given_no_serve_record_When_parsed_Then_none(string? json)
    {
        // Given / When / Then
        Assert.Null(HostServeRecord.Parse(json));
    }

    [Fact]
    public void Given_a_wildcard_bind_When_mapped_Then_serve_keeps_it_and_does_not_wait_for_an_address()
    {
        // Given / When
        var s = new HostServeRecord("0.0.0.0", 9119, null).Settings;
        // Then
        Assert.Equal(new ServeSettings(true, "0.0.0.0", 9119, false, "mercury/serve.token"), s);
    }

    [Fact]
    public void Given_the_environment_When_the_lock_folder_is_found_Then_it_follows_hermes_order()
    {
        // Given / When / Then
        Assert.Equal("/locks", HostServeRecord.LockDir(n => n == "HERMES_GATEWAY_LOCK_DIR" ? "/locks" : "/state", "/u"));
        Assert.Equal(Path.Combine("/state", "hermes", "gateway-locks"), HostServeRecord.LockDir(n => n == "XDG_STATE_HOME" ? "/state" : null, "/u"));
        Assert.Equal(Path.Combine("/u", ".local", "state", "hermes", "gateway-locks"), HostServeRecord.LockDir(n => n == "XDG_STATE_HOME" ? "relative" : null, "/u"));
        Assert.Equal(Path.Combine("/u", ".local", "state", "hermes", "gateway-locks"), HostServeRecord.LockDir(_ => null, "/u"));
    }

    [Fact]
    public void Given_a_token_When_checked_against_the_record_Then_only_the_live_serves_token_matches()
    {
        // Given: Hermes publishes sha256(token) hex, first 16 characters (gateway/host_rendezvous.py token_fingerprint).
        const string fingerprint = "9f86d081884c7d65";
        // When / Then
        Assert.True(HostServeRecord.TokenMatches("test", fingerprint));
        Assert.False(HostServeRecord.TokenMatches("other", fingerprint));
        Assert.False(HostServeRecord.TokenMatches("test", null));
        Assert.False(HostServeRecord.TokenMatches("", ""));
        Assert.False(HostServeRecord.TokenMatches("test", "9f86d081884c7d6f"));
        Assert.False(HostServeRecord.TokenMatches("", "e3b0c44298fc1c14"));
    }
}

public class ServeKeeperHealthTests
{
    private sealed class FakeRestClient : Mercury.Core.Gateway.IRestClient
    {
        public Task<Mercury.Core.Gateway.RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default) =>
            Task.FromResult(new Mercury.Core.Gateway.RestResponse(null, null, false));

        public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default) =>
            Task.FromResult<JsonNode?>(null);

        public void Dispose() { }
    }

    private static GatewayFacts WithKeeper(string state) => new()
    {
        ServeKeeper = new ServeKeeperFacts(new ServeSettings(true, "10.0.0.5", 9119, true, null),
            ServeStatus.Parse($$"""{"version":1,"state":"{{state}}","last_error":"10.0.0.5 never appeared on this machine in 10 min"}""")),
    };

    [Fact]
    public void Given_the_keeper_gave_up_When_judged_Then_the_machine_gets_an_amber_warning_with_the_reason()
    {
        // Given / When
        var issue = GatewayHealthRules.Evaluate(WithKeeper("gave-up")).Single(i => i.Kind == GatewayIssueKind.ServeKeeperGaveUp);
        // Then
        Assert.Equal(IssueSeverity.Amber, issue.Severity);
        Assert.Equal("10.0.0.5 never appeared on this machine in 10 min", issue.Raw);
    }

    [Fact]
    public void Given_the_keeper_is_fine_When_judged_Then_there_is_no_warning()
    {
        // Given / When / Then
        Assert.DoesNotContain(GatewayHealthRules.Evaluate(WithKeeper("managed")), i => i.Kind == GatewayIssueKind.ServeKeeperGaveUp);
        Assert.DoesNotContain(GatewayHealthRules.Evaluate(WithKeeper("external")), i => i.Kind == GatewayIssueKind.ServeKeeperGaveUp);
        Assert.DoesNotContain(GatewayHealthRules.Evaluate(new GatewayFacts()), i => i.Kind == GatewayIssueKind.ServeKeeperGaveUp);
    }

    [Fact]
    public void Given_the_gave_up_warning_When_worded_Then_it_names_the_setting_that_retries()
    {
        // Given
        var issues = GatewayHealthRules.Evaluate(WithKeeper("gave-up"));
        // When
        var notice = GatewayHealthWording.Notice("Studio", issues, hasService: true)!;
        // Then
        Assert.Equal("Studio: Mercury stopped restarting its connection", notice.Title);
        Assert.Contains("Keep Mercury's connection running", notice.Items[0].Text);
        Assert.Contains("10.0.0.5 never appeared", notice.Raw);
    }

    [Fact]
    public async Task Given_a_machine_with_keeper_files_When_its_facts_are_read_Then_the_keeper_state_comes_with_them()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        await files.MkdirAsync("/h/mercury");
        await files.WriteTextAsync("/h/mercury/serve.json", new ServeSettings(true, "10.0.0.5", 9119, true, null).ToJson());
        await files.WriteTextAsync("/h/mercury/serve-status.json", """{"version":1,"state":"gave-up","last_error":"x"}""");
        var reader = new GatewayFactsReader(new FakeRestClient(), () => null, files);
        // When
        var facts = await reader.ReadAsync();
        // Then
        Assert.True(facts.ServeKeeper!.GaveUp);
    }
}

public class BackendMoveTests
{
    private static readonly ServeSettings Keeper = new(true, "10.0.0.5", 9119, true, "mercury/serve.token");

    private static BackendMove Move(string state, string? old = "10.0.0.5:9119", string? servedBy = "serve") => new(state, old, old, servedBy);

    [Fact]
    public void Given_the_status_route_answer_When_parsed_Then_the_state_addresses_and_answering_server_are_read()
    {
        // Given
        var json = JsonNode.Parse("""
            {"state":"done","step":"verify","steps":[],"message":"","old_address":"10.0.0.5:9119","new_address":"10.0.0.5:9119",
             "started_at":1.0,"finished_at":2.0,"manual_steps":[],"reason":null,"log_tail":[],"launcher":null,"served_by":"webapp",
             "now":3.0,"profile":null,"commands":{}}
            """);
        // When
        var move = BackendMove.Parse(json)!;
        // Then
        Assert.Equal(new BackendMove("done", "10.0.0.5:9119", "10.0.0.5:9119", "webapp"), move);
        Assert.True(move.Done);
    }

    [Fact]
    public void Given_a_home_never_moved_When_parsed_Then_the_state_is_none_with_no_addresses()
    {
        // Given / When
        var move = BackendMove.Parse(JsonNode.Parse("""{"state":"none","old_address":"","new_address":"","served_by":"serve"}"""))!;
        // Then
        Assert.Equal(new BackendMove("none", null, null, "serve"), move);
        Assert.False(move.Done);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("[]")]
    [InlineData("""{"detail":"Not Found"}""")]
    public void Given_no_usable_answer_When_parsed_Then_none(string? json)
    {
        // Given / When / Then
        Assert.Null(BackendMove.Parse(json is null ? null : JsonNode.Parse(json)));
    }

    [Theory]
    [InlineData("127.0.0.1:9119", 9119)]
    [InlineData("[fd00::5]:9120", 9120)]
    [InlineData("studio.local:80", 80)]
    [InlineData("9119", null)]
    [InlineData("host:", null)]
    [InlineData("host:-1", null)]
    [InlineData("host:70000", null)]
    [InlineData(null, null)]
    public void Given_hermes_address_spelling_When_the_port_is_read_Then_only_a_valid_port_comes_out(string? address, int? port)
    {
        // Given / When / Then
        Assert.Equal(port, BackendMove.PortOf(address));
    }

    [Fact]
    public void Given_a_finished_move_of_the_keepers_port_When_asked_Then_the_keeper_is_not_needed_and_the_reason_names_the_address()
    {
        // Given / When
        var why = BackendMove.KeeperNotNeeded(Move("done"), null, Keeper, dialsKeeperAddress: false, "Studio");
        // Then
        Assert.NotNull(why);
        Assert.StartsWith("Studio's gateway now serves 10.0.0.5:9119 itself", why);
        Assert.Contains("Webapp", why);
    }

    [Fact]
    public void Given_a_finished_move_on_another_host_with_the_keepers_port_When_asked_Then_the_keeper_is_not_needed()
    {
        // Given / When / Then
        Assert.NotNull(BackendMove.KeeperNotNeeded(Move("done", "127.0.0.1:9119"), null, Keeper, false, "Studio"));
    }

    [Fact]
    public void Given_a_finished_move_of_another_port_When_asked_Then_the_keeper_is_still_offered()
    {
        // Given / When / Then
        Assert.Null(BackendMove.KeeperNotNeeded(Move("done", "127.0.0.1:9200"), null, Keeper, false, "Studio"));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("running")]
    [InlineData("failed")]
    [InlineData("rolled_back")]
    [InlineData("restored")]
    public void Given_a_move_that_is_not_finished_or_was_undone_When_asked_Then_the_keeper_is_still_offered(string state)
    {
        // Given / When / Then
        Assert.Null(BackendMove.KeeperNotNeeded(Move(state), null, Keeper, false, "Studio"));
    }

    [Fact]
    public void Given_a_finished_move_and_no_keeper_address_When_asked_Then_the_keeper_is_not_needed()
    {
        // Given / When / Then
        Assert.NotNull(BackendMove.KeeperNotNeeded(Move("done"), null, null, false, "Studio"));
    }

    [Theory]
    [InlineData("webapp", true, true)]
    [InlineData("gateway", true, true)]
    [InlineData("serve", true, false)]
    [InlineData("webapp", false, false)]
    public void Given_the_server_that_answered_Mercury_When_asked_Then_only_the_gateway_on_the_dialed_address_makes_the_keeper_unneeded(string servedBy, bool dialed, bool notNeeded)
    {
        // Given
        var move = Move("none", null, servedBy);
        // When
        var why = BackendMove.KeeperNotNeeded(move, null, Keeper, dialed, "Studio");
        // Then
        Assert.Equal(notNeeded, why is not null);
    }

    [Fact]
    public void Given_the_keeper_reported_its_address_moved_When_asked_without_the_route_Then_the_keeper_is_not_needed()
    {
        // Given
        var keeper = new ServeKeeperFacts(Keeper, ServeStatus.Parse("""{"version":1,"state":"moved-to-webapp"}"""));
        // When
        var why = BackendMove.KeeperNotNeeded(null, keeper, Keeper, false, "Studio");
        // Then
        Assert.StartsWith("Studio's gateway now serves 10.0.0.5:9119 itself", why);
    }

    [Fact]
    public void Given_an_older_hermes_and_a_running_keeper_When_asked_Then_the_keeper_is_still_offered()
    {
        // Given
        var keeper = new ServeKeeperFacts(Keeper, ServeStatus.Parse("""{"version":1,"state":"managed"}"""));
        // When / Then
        Assert.Null(BackendMove.KeeperNotNeeded(null, keeper, Keeper, true, "Studio"));
    }

    [Fact]
    public void Given_a_keeper_that_gave_up_where_it_is_not_needed_When_judged_Then_there_is_no_warning()
    {
        // Given
        var facts = new GatewayFacts
        {
            ServeKeeper = new ServeKeeperFacts(Keeper, ServeStatus.Parse("""{"version":1,"state":"gave-up","last_error":"serve exited quickly 6 times in a row (last: exit 78)"}""")),
            ServeNotNeeded = true,
        };
        // When / Then
        Assert.DoesNotContain(GatewayHealthRules.Evaluate(facts), i => i.Kind == GatewayIssueKind.ServeKeeperGaveUp);
        Assert.Contains(GatewayHealthRules.Evaluate(facts with { ServeNotNeeded = false }), i => i.Kind == GatewayIssueKind.ServeKeeperGaveUp);
    }

    private sealed class RouteRest(Func<string, JsonNode?> answer) : Mercury.Core.Gateway.IRestClient
    {
        public List<string> Gets { get; } = [];

        public Task<Mercury.Core.Gateway.RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default)
        {
            Gets.Add(path);
            return Task.FromResult(new Mercury.Core.Gateway.RestResponse(answer(path), null, false));
        }

        public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default) =>
            throw new InvalidOperationException("the health read only GETs");

        public void Dispose() { }
    }

    [Fact]
    public async Task Given_a_machine_whose_old_backend_was_moved_When_its_facts_are_read_Then_the_move_comes_with_them_from_the_status_route_only()
    {
        // Given
        var rest = new RouteRest(path => path switch
        {
            "/api/status" => JsonNode.Parse("""{"gateway_running":true}"""),
            BackendMove.StatusRoute => JsonNode.Parse("""{"state":"done","old_address":"10.0.0.5:9119","new_address":"10.0.0.5:9119","served_by":"webapp"}"""),
            _ => null,
        });
        // When
        var facts = await new GatewayFactsReader(rest, () => null).ReadAsync();
        // Then
        Assert.Equal(new BackendMove("done", "10.0.0.5:9119", "10.0.0.5:9119", "webapp"), facts.BackendMove);
        Assert.DoesNotContain(rest.Gets, p => p.StartsWith("/api/gateway/migrate/backends/plan", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Given_a_hermes_without_the_route_When_read_twice_Then_the_move_is_unknown_and_the_route_is_asked_once()
    {
        // Given
        var rest = new RouteRest(path => path == BackendMove.StatusRoute
            ? throw new Mercury.Core.Gateway.GatewayRpcException("GET " + path, 404, "Not Found")
            : JsonNode.Parse("""{"gateway_running":true}"""));
        var reader = new GatewayFactsReader(rest, () => null);
        // When
        var first = await reader.ReadAsync();
        var second = await reader.ReadAsync();
        // Then
        Assert.Null(first.BackendMove);
        Assert.Null(second.BackendMove);
        Assert.True(second.Running);
        Assert.Single(rest.Gets, p => p == BackendMove.StatusRoute);
    }

    [Fact]
    public async Task Given_the_route_fails_otherwise_When_read_twice_Then_it_is_asked_again()
    {
        // Given
        var rest = new RouteRest(path => path == BackendMove.StatusRoute
            ? throw new Mercury.Core.Gateway.GatewayRpcException("GET " + path, 500, "boom")
            : JsonNode.Parse("""{"gateway_running":true}"""));
        var reader = new GatewayFactsReader(rest, () => null);
        // When
        await reader.ReadAsync();
        var facts = await reader.ReadAsync();
        // Then
        Assert.Null(facts.BackendMove);
        Assert.Equal(2, rest.Gets.Count(p => p == BackendMove.StatusRoute));
    }
}
