using System.Text.Json;
using System.Text.Json.Nodes;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class GatewayConnectionTests
{
    private static GatewayEndpoint Endpoint(string origin = "http://127.0.0.1:50460", string[]? caps = null) => new()
    {
        ApiOrigin = origin, InstanceId = "inst", ProfileId = "/home/u/.hermes", RuntimeProtocol = 1,
        Capabilities = caps ?? ["session-authority-v1"],
    };

    [Fact]
    public void Given_a_loopback_session_authority_endpoint_When_asserting_local_Then_it_passes_and_names_its_socket()
    {
        // Given
        var endpoint = Endpoint();

        // When
        var error = Record.Exception(endpoint.AssertLocal);

        // Then
        Assert.Null(error);
        Assert.Equal("ws://127.0.0.1:50460/api/ws", endpoint.WebSocketUri.ToString());
    }

    [Theory]
    [InlineData("http://192.168.1.5:50460")]
    [InlineData("http://127.0.0.1")]
    [InlineData("http://127.0.0.1:50460/sub")]
    [InlineData("http://u:p@127.0.0.1:50460")]
    public void Given_an_endpoint_that_is_not_bare_loopback_When_asserting_local_Then_it_is_refused(string origin)
    {
        // Given
        var endpoint = Endpoint(origin);

        // When
        var error = Record.Exception(endpoint.AssertLocal);

        // Then
        Assert.IsType<GatewayConnectException>(error);
    }

    [Fact]
    public void Given_an_endpoint_without_session_authority_When_asserting_local_Then_it_is_refused()
    {
        // Given
        var endpoint = Endpoint(caps: ["event-replay-v1"]);

        // When
        var error = Record.Exception(endpoint.AssertLocal);

        // Then
        Assert.IsType<GatewayConnectException>(error);
    }

    [Theory]
    [InlineData("ready", null, true)]
    [InlineData("draining", "restart_wait", true)]
    [InlineData("draining", "update_paused", false)]
    [InlineData("starting", null, false)]
    public void Given_an_ensure_answer_When_judging_it_Then_only_ready_or_a_restart_wait_is_attachable(string state, string? reason, bool attachable)
    {
        // Given
        var result = new GatewayEnsureResult { State = state, ReasonCode = reason, Endpoint = Endpoint() };

        // When
        var actual = result.Attachable;

        // Then
        Assert.Equal(attachable, actual);
    }

    [Fact]
    public void Given_ensure_output_with_log_lines_When_reading_it_Then_the_last_json_line_is_parsed()
    {
        // Given
        var stdout = "starting gateway...\n{\"state\":\"ready\",\"endpoint\":{\"api_origin\":\"http://127.0.0.1:1\",\"instance_id\":\"i\",\"profile_id\":\"/p\",\"runtime_protocol\":1,\"capabilities\":[]}}\n";

        // When
        var result = JsonSerializer.Deserialize<GatewayEnsureResult>(HermesCli.LastJsonLine(stdout));

        // Then
        Assert.Equal(("ready", "i"), (result?.State, result?.Endpoint?.InstanceId));
    }

    [Fact]
    public void Given_an_interactive_ticket_When_building_the_request_Then_it_asks_for_a_host_scoped_session_ticket()
    {
        // Given
        var endpoint = Endpoint();

        // When
        var request = JsonNode.Parse(LocalTicketMinter.BuildRequest(endpoint, "interactive"))!;

        // Then
        Assert.Equal("session-ticket", request["verb"]?.GetValue<string>());
        Assert.Equal(("/home/u/.hermes", "inst", "host"), (request["params"]?["profile_id"]?.GetValue<string>(),
            request["params"]?["instance_id"]?.GetValue<string>(), request["params"]?["scope"]?.GetValue<string>()));
    }

    [Fact]
    public void Given_a_grant_for_the_asked_instance_and_profile_When_parsing_Then_the_ticket_is_returned()
    {
        // Given
        var line = """{"ok":true,"protocol":1,"id":1,"result":{"ticket":"T1","instance_id":"inst","profile_id":"/home/u/.hermes"}}""";

        // When
        var ticket = LocalTicketMinter.ParseReply(line, Endpoint());

        // Then
        Assert.Equal("T1", ticket);
    }

    [Theory]
    [InlineData("""{"ok":true,"protocol":1,"id":1,"result":{"ticket":"T1","instance_id":"other","profile_id":"/home/u/.hermes"}}""")]
    [InlineData("""{"ok":true,"protocol":1,"id":1,"result":{"ticket":"T1","instance_id":"inst","profile_id":"/elsewhere"}}""")]
    [InlineData("""{"ok":false,"protocol":1,"id":1,"error":"denied"}""")]
    [InlineData("""{"ok":false,"protocol":1,"id":1,"result":{"ticket":"T1","instance_id":"inst","profile_id":"/home/u/.hermes"}}""")]
    [InlineData("""{"ok":true,"protocol":1,"id":1,"result":{"ticket":"","instance_id":"inst","profile_id":"/home/u/.hermes"}}""")]
    [InlineData("not json")]
    public void Given_a_reply_that_is_not_the_asked_grant_When_parsing_Then_it_is_refused(string line)
    {
        // Given
        var endpoint = Endpoint();

        // When
        var error = Record.Exception(() => LocalTicketMinter.ParseReply(line, endpoint));

        // Then
        Assert.IsType<GatewayConnectException>(error);
    }

    [Fact]
    public void Given_a_remote_https_server_under_a_path_When_building_its_socket_url_Then_it_is_wss_with_the_token_escaped()
    {
        // Given
        var remote = new GatewayTarget.Remote(new Uri("https://example.test/hermes/"), "a+b/c");

        // When
        var uri = GatewayConnector.RemoteWebSocketUri(remote);

        // Then
        Assert.Equal("wss://example.test/hermes/api/ws?token=a%2Bb%2Fc", uri.AbsoluteUri);
    }
}
