using System.Text.Json.Nodes;
using Mercury.Core.Agents;

namespace Mercury.Tests;

public class McpPluginOwnerTests
{
    private static McpServer One(string server) => AgentParse.McpServers(JsonNode.Parse("{\"servers\":[" + server + "]}")).Single();

    [Fact]
    public void Given_a_config_server_with_a_plugin_value_When_parsed_Then_it_is_not_plugin_owned()
    {
        // Given
        var json = """{"name":"a","command":"x","source":"config","plugin":"p"}""";

        // When
        var server = One(json);

        // Then
        Assert.False(server.FromPlugin);
    }

    [Fact]
    public void Given_a_server_without_source_and_a_non_text_plugin_When_parsed_Then_it_is_not_plugin_owned()
    {
        // Given
        var json = """{"name":"a","command":"x","plugin":{"k":1}}""";

        // When
        var server = One(json);

        // Then
        Assert.False(server.FromPlugin);
    }

    [Fact]
    public void Given_a_plugin_source_When_parsed_Then_it_is_plugin_owned()
    {
        // Given
        var json = """{"name":"a","command":"x","source":"plugin","plugin":"p"}""";

        // When
        var server = One(json);

        // Then
        Assert.True(server.FromPlugin);
    }

    [Fact]
    public void Given_no_source_and_an_empty_plugin_name_When_parsed_Then_it_is_not_plugin_owned()
    {
        // Given
        var json = """{"name":"a","command":"x","plugin":""}""";

        // When
        var server = One(json);

        // Then
        Assert.False(server.FromPlugin);
    }

    [Fact]
    public void Given_no_source_and_a_named_plugin_When_parsed_Then_it_is_plugin_owned()
    {
        // Given
        var json = """{"name":"a","command":"x","plugin":"p"}""";

        // When
        var server = One(json);

        // Then
        Assert.True(server.FromPlugin);
    }
}
