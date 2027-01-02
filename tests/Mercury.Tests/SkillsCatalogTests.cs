using System.Text.Json.Nodes;
using Mercury.Core.Agents;
using Mercury.Core.Skills;

namespace Mercury.Tests;

public class SkillsCatalogTests
{
    private static AgentRow A(string name) => new(name, "/h/" + name, false, null, null, 0, null, null, null, null);

    private static SkillRow S(string name, bool on = true, string provenance = "bundled", int usage = 0, string description = "d") =>
        new(name, description, "cat", on, false, provenance, Usage: usage);

    [Fact]
    public void Given_agents_on_two_machines_When_built_Then_one_row_per_skill_name_with_every_holder()
    {
        // When
        var skills = SkillsCatalog.Build(
        [
            ("local", "This device", A("deceit"), [S("arxiv"), S("relay", provenance: "agent", description: "mine")]),
            ("blinky", "Blinky", A("khost"), [S("ARXIV", on: false), S("relay", provenance: "hub", usage: 5, description: "theirs")]),
        ]);

        // Then
        Assert.Equal(["arxiv", "relay"], skills.Select(s => s.Name.ToLowerInvariant()));
        var arxiv = skills[0];
        Assert.Equal((2, 1), (arxiv.Holders.Count, arxiv.On));
        Assert.Equal(["Blinky", "This device"], arxiv.Holders.Select(h => h.HostLabel));
        var relay = skills[1];
        Assert.Equal("agent", relay.Provenance);
        Assert.Equal("theirs", relay.Description);
    }

    [Fact]
    public void Given_a_revoked_copy_When_built_Then_the_words_come_from_a_good_copy_and_each_copy_is_its_own_holder()
    {
        // Given: one agent holds "relay" in two folders, one of them revoked; another agent holds a good copy
        var revoked = new SkillRow("relay", "Delisted: exfiltrates keys", "c", false, false, "hub", Path: "/h/a/skills/x/relay", Revoked: "Delisted: exfiltrates keys");
        var good = new SkillRow("relay", "Relays requests", "c", true, false, "agent", Path: "/h/a/skills/relay");

        // When
        var skill = Assert.Single(SkillsCatalog.Build([("local", "Here", A("a"), [revoked, good])]));

        // Then
        Assert.Equal("Relays requests", skill.Description);
        Assert.True(skill.AnyRevoked);
        Assert.Equal(2, skill.Holders.Select(h => h.Key).Distinct().Count());
        Assert.Single(skill.Holders.Select(h => h.AgentKey).Distinct());
    }

    [Fact]
    public void Given_skills_When_filtered_Then_source_and_text_both_apply_and_an_agent_name_matches()
    {
        // Given
        var skills = SkillsCatalog.Build(
        [
            ("local", "This device", A("deceit"), [S("arxiv"), S("relay", provenance: "agent"), S("weather", provenance: "hub")]),
        ]);

        // When / Then
        Assert.Equal(["relay"], SkillsCatalog.Filter(skills, SkillSource.Learned, "").Select(s => s.Name));
        Assert.Equal(["weather"], SkillsCatalog.Filter(skills, SkillSource.All, "WEATH").Select(s => s.Name));
        Assert.Equal(3, SkillsCatalog.Filter(skills, SkillSource.All, "deceit").Count);
        Assert.Empty(SkillsCatalog.Filter(skills, SkillSource.External, ""));
    }

    [Fact]
    public void Given_a_skills_answer_When_parsed_Then_path_and_revoked_are_read()
    {
        // When
        var rows = AgentParse.Skills(JsonNode.Parse("""[{"name":"bad","description":"Delisted","enabled":false,"path":"/h/skills/bad","revoked":"Delisted"},{"name":"ok","path":"/h/skills/ok"}]"""));

        // Then
        Assert.Equal(("/h/skills/bad", true, "Delisted"), (rows[0].Path, rows[0].IsRevoked, rows[0].Revoked));
        Assert.False(rows[1].IsRevoked);
    }

    [Theory]
    [InlineData("---\nname: x\n---\n# Title\nbody", "# Title\nbody")]
    [InlineData("---\r\nname: x\r\n---\r\n\r\n# T", "# T")]
    [InlineData("# No front matter", "# No front matter")]
    public void Given_a_skill_md_When_its_body_is_taken_Then_the_front_matter_is_gone(string md, string expected)
    {
        // When / Then
        Assert.Equal(expected, SkillsCatalog.Body(md));
    }

    [Fact]
    public void Given_hub_answers_When_parsed_Then_pages_search_hits_and_details_read()
    {
        // Given
        var page = JsonNode.Parse("""{"items":[{"name":"1password","description":"op","source":"official","identifier":"official/1password"},{"name":""}],"page":2,"total_pages":100,"total":2400}""");
        var search = JsonNode.Parse("""{"results":[{"name":"weather","description":"forecasts"}]}""");
        var detail = JsonNode.Parse("""{"info":{"name":"1password","tags":["security"],"skill_md_preview":"# 1Password"}}""");

        // When
        var p = HubParse.Page(page);
        var hits = HubParse.Search(search);
        var d = HubParse.Detail(detail);

        // Then
        Assert.Equal((1, 2, 100, 2400), (p.Items.Count, p.Page, p.TotalPages, p.Total));
        Assert.Equal("official/1password", p.Items[0].InstallId);
        Assert.Equal("weather", Assert.Single(hits).InstallId);
        Assert.Equal(["security"], d!.Tags);
        Assert.Equal("# 1Password", d.Preview);
        Assert.Null(HubParse.Detail(JsonNode.Parse("""{"info":{}}""")));
    }
}
