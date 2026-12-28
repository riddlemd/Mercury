using System.Text.Json.Nodes;
using Mercury.Core.Agents;
using Mercury.Core.Settings;

namespace Mercury.Tests;

public class ModelFallbackKeyTests
{
    [Theory]
    [InlineData("""{"model":{"default":"d","model":"m","name":"n"}}""", "d")]
    [InlineData("""{"model":{"default":"","model":"m","name":"n"}}""", "m")]
    [InlineData("""{"model":{"model":"m","name":"n"}}""", "m")]
    [InlineData("""{"model":{"name":"n"}}""", "n")]
    [InlineData("""{"model":{"default":" ","name":"n"}}""", "n")]
    [InlineData("""{"model":"plain"}""", "plain")]
    public void Given_a_model_block_When_either_parser_reads_it_Then_both_pick_the_key_hermes_does(string config, string expected)
    {
        // Given
        var node = JsonNode.Parse(config);

        // When
        var fromAgentPage = AgentParse.Settings(node).Model;
        var fromSettings = HermesSettings.Parse(node).Model;

        // Then
        Assert.Equal((expected, expected), (fromAgentPage, fromSettings));
    }
}
