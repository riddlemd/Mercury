using System.Text.Json.Nodes;
using Mercury.Core.Chat;

namespace Mercury.Tests;

public class ContextBreakdownTests
{
    [Fact]
    public void Given_the_gateways_breakdown_When_parsed_Then_categories_and_figures_read_from_it()
    {
        // Given
        var json = (JsonObject)JsonNode.Parse("""
            {"categories":[{"color":"var(--context-usage-system)","id":"system_prompt","label":"System prompt","tokens":3000},
                           {"color":"var(--context-usage-conversation)","id":"conversation","label":"Conversation","tokens":9000},
                           {"id":"memory","tokens":0}],
             "context_max":1000000,"context_percent":12,"context_used":120000,"estimated_total":12000,
             "context_estimated":true,"context_source":"estimate","model":"m"}
            """)!;

        // When
        var breakdown = ContextBreakdown.Parse(json)!;

        // Then
        Assert.Equal((120000L, 1000000L, 12, true, 12000L), (breakdown.Used, breakdown.Max, breakdown.Percent, breakdown.Estimated, breakdown.EstimatedTotal));
        Assert.Equal(["system_prompt:System prompt:3000", "conversation:Conversation:9000", "memory:memory:0"],
            breakdown.Categories.Select(c => $"{c.Id}:{c.Label}:{c.Tokens}"));
        Assert.Equal(75, breakdown.Share(breakdown.Categories[1]));
    }

    [Fact]
    public void Given_a_reply_without_categories_When_parsed_Then_there_is_no_breakdown()
    {
        // Given
        var json = (JsonObject)JsonNode.Parse("""{"context_used":1}""")!;

        // When
        var breakdown = ContextBreakdown.Parse(json);

        // Then
        Assert.Null(breakdown);
    }

    [Fact]
    public void Given_no_percent_When_parsed_Then_it_is_used_over_max()
    {
        // Given
        var json = (JsonObject)JsonNode.Parse("""{"categories":[],"context_used":250,"context_max":1000}""")!;

        // When
        var breakdown = ContextBreakdown.Parse(json)!;

        // Then
        Assert.Equal(25, breakdown.Percent);
    }
}
