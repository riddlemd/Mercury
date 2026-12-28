using System.Text.Json.Nodes;
using Mercury.Core.Gateway.Health;
using Mercury.Core.Groups;

namespace Mercury.Tests;

public class CollabMachineNameTests
{
    [Fact]
    public void Given_a_config_with_the_setting_When_read_Then_the_trimmed_name_is_returned()
    {
        // Given
        var config = JsonNode.Parse("""{"mercury":{"machine_name":"  Tower "}}""");

        // When
        var name = CollabMachineName.Configured(config);

        // Then
        Assert.Equal("Tower", name);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"mercury":{}}""")]
    [InlineData("""{"mercury":{"machine_name":""}}""")]
    [InlineData("""{"mercury":{"machine_name":"   "}}""")]
    [InlineData("""{"mercury":"x"}""")]
    [InlineData("""{"mercury":{"machine_name":5}}""")]
    public void Given_a_config_without_a_usable_setting_When_read_Then_there_is_none(string json)
    {
        Assert.Null(CollabMachineName.Configured(JsonNode.Parse(json)));
    }

    [Fact]
    public void Given_a_name_When_the_patch_is_made_Then_it_is_a_sparse_write_of_that_one_key()
    {
        // When
        var patch = CollabMachineName.Patch("  Tower ");

        // Then
        Assert.Equal("""{"mercury":{"machine_name":"Tower"}}""", patch.ToJsonString());
    }

    [Fact]
    public void Given_a_blank_name_When_the_patch_is_made_Then_it_clears_the_setting_so_the_hostname_stands()
    {
        Assert.Equal("""{"mercury":{"machine_name":""}}""", CollabMachineName.Patch("   ").ToJsonString());
    }

    [Theory]
    [InlineData("studio-mac", "Studio-Mac", true)]
    [InlineData("Studio-Mac.local", "studio-mac", true)]
    [InlineData("Studio-Mac", "Tower", false)]
    [InlineData("", "", false)]
    [InlineData("Studio-Mac", null, false)]
    public void Given_two_machine_names_When_compared_Then_case_and_domain_do_not_count(string a, string? b, bool same)
    {
        Assert.Equal(same, CollabMachineName.Same(a, b));
    }

    [Fact]
    public void Given_a_setting_and_a_hostname_When_the_effective_name_is_taken_Then_the_setting_replaces_the_hostname()
    {
        Assert.Equal("Tower", CollabMachineName.Effective("Tower", "Studio-Mac"));
        Assert.Equal("Studio-Mac", CollabMachineName.Effective(null, "Studio-Mac"));
        Assert.Equal("", CollabMachineName.Effective(null, null));
    }

    [Fact]
    public void Given_a_machine_hosting_a_member_whose_group_name_matches_the_hostname_When_checked_Then_there_is_no_mismatch()
    {
        // Given / When
        var mismatch = CollabMachineName.Check(["studio-mac"], configured: null, hostname: "Studio-Mac.local");

        // Then
        Assert.Null(mismatch);
    }

    [Fact]
    public void Given_a_hostname_the_group_does_not_use_When_checked_Then_the_mismatch_names_both_sides()
    {
        // When
        var mismatch = CollabMachineName.Check(["Studio-Mac", "Studio-Mac"], configured: null, hostname: "host-7");

        // Then
        Assert.NotNull(mismatch);
        Assert.Equal("host-7", mismatch.Name);
        Assert.Equal("hostname", mismatch.Source);
        Assert.Equal(["Studio-Mac"], mismatch.Members);
    }

    [Fact]
    public void Given_a_setting_that_matches_the_group_When_checked_Then_the_hostname_is_not_needed()
    {
        Assert.Null(CollabMachineName.Check(["Studio-Mac"], configured: "studio-mac", hostname: "host-7"));
    }

    [Fact]
    public void Given_a_setting_that_does_not_match_the_group_When_checked_Then_the_setting_is_reported_even_though_the_hostname_matches()
    {
        // When
        var mismatch = CollabMachineName.Check(["Studio-Mac"], configured: "Tower", hostname: "Studio-Mac");

        // Then
        Assert.Equal(("Tower", "setting"), (mismatch!.Name, mismatch.Source));
    }

    [Fact]
    public void Given_a_machine_hosting_members_under_two_names_When_one_matches_Then_there_is_no_mismatch()
    {
        Assert.Null(CollabMachineName.Check(["Tower", "Studio-Mac"], configured: null, hostname: "studio-mac"));
    }

    [Fact]
    public void Given_a_machine_that_hosts_no_member_When_checked_Then_there_is_nothing_to_warn_about()
    {
        Assert.Null(CollabMachineName.Check([], configured: null, hostname: "host-7"));
    }

    [Fact]
    public void Given_a_machine_whose_name_is_unknown_When_checked_Then_there_is_no_warning_rather_than_a_guess()
    {
        Assert.Null(CollabMachineName.Check(["Studio-Mac"], configured: null, hostname: null));
    }
}

public class CollabMachineNameHealthTests
{
    private static GatewayFacts WithMismatch => new() { NameMismatch = new NameMismatch("host-7", "hostname", ["Studio-Mac"]) };

    [Fact]
    public void Given_a_name_that_does_not_match_When_the_gateway_is_judged_Then_it_is_one_amber_issue_carrying_both_names()
    {
        // When
        var issue = Assert.Single(GatewayHealthRules.Evaluate(WithMismatch));

        // Then
        Assert.Equal(GatewayIssueKind.NameMismatch, issue.Kind);
        Assert.Equal(IssueSeverity.Amber, issue.Severity);
        Assert.Equal("host-7", issue.Subject);
        Assert.Equal("Studio-Mac", issue.Expected);
    }

    [Fact]
    public void Given_no_mismatch_When_the_gateway_is_judged_Then_there_is_no_issue()
    {
        Assert.Empty(GatewayHealthRules.Evaluate(new GatewayFacts()));
    }

    [Fact]
    public void Given_the_mismatch_notice_When_worded_Then_it_says_what_to_set_and_where_without_a_command()
    {
        // Given
        var issues = GatewayHealthRules.Evaluate(WithMismatch);

        // When
        var notice = GatewayHealthWording.Notice("Tower", issues, hasService: true)!;

        // Then
        Assert.Equal("Tower: its name doesn't match the collab group", notice.Title);
        var item = Assert.Single(notice.Items);
        Assert.Contains("Studio-Mac", item.Text, StringComparison.Ordinal);
        Assert.Contains("host-7", item.Text, StringComparison.Ordinal);
        Assert.Contains("Name in collab groups", item.Text, StringComparison.Ordinal);
        Assert.Empty(item.Commands);
        Assert.False(notice.CanSnooze);
    }

    [Fact]
    public void Given_a_mismatch_from_the_setting_When_worded_Then_it_says_the_name_comes_from_the_setting()
    {
        // Given
        var facts = new GatewayFacts { NameMismatch = new NameMismatch("Tower", "setting", ["Studio-Mac"]) };

        // When
        var item = Assert.Single(GatewayHealthWording.Notice("Tower", GatewayHealthRules.Evaluate(facts), hasService: true)!.Items);

        // Then
        Assert.Contains("(from its setting)", item.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_the_stats_and_config_When_facts_are_parsed_Then_the_hostname_and_the_setting_are_kept()
    {
        // Given
        var stats = JsonNode.Parse("""{"hostname":"host-7","os":"Darwin"}""");
        var config = JsonNode.Parse("""{"mercury":{"machine_name":"Tower"}}""");

        // When
        var facts = GatewayFactsReader.Parse(JsonNode.Parse("""{"gateway_running":true}"""), null, stats: stats, config: config);

        // Then
        Assert.Equal("host-7", facts.Hostname);
        Assert.Equal("Tower", facts.ConfiguredName);
    }

    [Fact]
    public void Given_no_stats_or_config_When_facts_are_parsed_Then_both_are_unknown()
    {
        var facts = GatewayFactsReader.Parse(JsonNode.Parse("""{"gateway_running":true}"""), null);
        Assert.Null(facts.Hostname);
        Assert.Null(facts.ConfiguredName);
    }

    [Fact]
    public void Given_the_stats_route_When_the_host_system_is_read_Then_the_hostname_comes_with_it()
    {
        var system = HostSystem.FromStats(JsonNode.Parse("""{"os":"Darwin","arch":"arm64","platform":"p","hostname":" host-7 "}"""));
        Assert.Equal("host-7", system.Hostname);
    }
}
