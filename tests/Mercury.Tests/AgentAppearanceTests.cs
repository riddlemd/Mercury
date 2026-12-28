using System.Text.Json.Nodes;
using Mercury.Core.Agents;
using Mercury.Core.Groups;
using Mercury.Core.Sessions;
using Mercury.Core.Tabs;

namespace Mercury.Tests;

public class AgentGlyphRuleTests
{
    [Theory]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    [InlineData("k", "k")]
    [InlineData("Kx", "Kx")]
    [InlineData("  K  ", "K")]
    [InlineData("🙂", "🙂")]
    [InlineData("👩‍💻", "👩‍💻")]
    [InlineData("🇨🇦", "🇨🇦")]
    [InlineData("🙂🙂", "🙂🙂")]
    public void Given_typed_text_When_checked_Then_it_is_trimmed_kept_as_typed_and_blank_clears(string? typed, string? expected)
    {
        // Given / When
        var (glyph, problem) = AgentAppearance.CheckGlyph(typed);

        // Then
        Assert.Equal(expected, glyph);
        Assert.Null(problem);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("🙂🙂🙂")]
    [InlineData("a🇨🇦b")]
    [InlineData("  abc  ")]
    public void Given_more_than_two_characters_When_checked_Then_it_is_refused_with_a_message(string typed)
    {
        // Given / When
        var (glyph, problem) = AgentAppearance.CheckGlyph(typed);

        // Then
        Assert.Null(glyph);
        Assert.Equal(AgentAppearance.GlyphTooLong, problem);
    }

    [Fact]
    public void Given_a_glyph_When_the_letter_is_asked_Then_the_glyph_wins_over_the_name()
    {
        // Given / When
        var letter = AgentAppearance.Letter("🙂", "Scout");

        // Then
        Assert.Equal("🙂", letter);
    }

    [Fact]
    public void Given_a_glyph_with_spaces_When_the_letter_is_asked_Then_the_spaces_are_dropped()
    {
        // Given / When
        var letter = AgentAppearance.Letter("  k ", "Scout");

        // Then
        Assert.Equal("k", letter);
    }

    [Theory]
    [InlineData(null, "scout", "S")]
    [InlineData("  ", "scout", "S")]
    [InlineData(null, "", "?")]
    [InlineData(null, null, "?")]
    [InlineData(null, "🙂 mood", "🙂")]
    public void Given_no_glyph_When_the_letter_is_asked_Then_it_is_the_first_character_of_the_name_in_capitals_or_a_question_mark(string? glyph, string? name, string expected)
    {
        // Given / When
        var letter = AgentAppearance.Letter(glyph, name);

        // Then
        Assert.Equal(expected, letter);
    }

    [Fact]
    public void Given_a_lower_case_glyph_When_the_letter_is_asked_Then_its_case_is_kept()
    {
        // Given / When
        var letter = AgentAppearance.Letter("k", "Scout");

        // Then
        Assert.Equal("k", letter);
    }

    [Theory]
    [InlineData("#abc", "#aabbcc")]
    [InlineData("#AABBCC", "#aabbcc")]
    [InlineData("  #3366Cc ", "#3366cc")]
    public void Given_a_hex_colour_When_checked_Then_it_is_normalised_to_lower_case_six_digits(string typed, string expected)
    {
        // Given / When
        var (color, problem) = AgentAppearance.CheckColor(typed);

        // Then
        Assert.Equal(expected, color);
        Assert.Null(problem);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("red")]
    [InlineData("abc")]
    [InlineData("#abcd")]
    [InlineData("#12345")]
    [InlineData("#1234567")]
    [InlineData("#ggg")]
    [InlineData("hsl(10 60% 50%)")]
    public void Given_anything_else_When_the_colour_is_checked_Then_it_is_refused_with_a_message(string? typed)
    {
        // Given / When
        var (color, problem) = AgentAppearance.CheckColor(typed);

        // Then
        Assert.Null(color);
        Assert.Equal(AgentAppearance.ColorInvalid, problem);
    }

    [Theory]
    [InlineData("#00F279", false)]
    [InlineData("#123456", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Given_a_colour_When_asked_if_custom_Then_only_a_set_colour_outside_the_presets_is(string? color, bool expected)
    {
        // Given / When
        var custom = AgentAppearance.IsCustom(color, AgentSummaries.Colors);

        // Then
        Assert.Equal(expected, custom);
    }

    [Theory]
    [InlineData("#ABC", "#aabbcc")]
    [InlineData("hsl(1 2% 3%)", "#808080")]
    [InlineData(null, "#808080")]
    public void Given_a_colour_When_given_to_the_native_picker_Then_it_is_six_digit_hex_or_grey(string? color, string expected)
    {
        // Given / When
        var hex = AgentAppearance.HexOr(color);

        // Then
        Assert.Equal(expected, hex);
    }
}

public class AgentGlyphParseTests
{
    [Fact]
    public void Given_an_appearance_with_a_glyph_When_the_directory_is_parsed_Then_the_row_carries_it_and_a_blank_one_is_none()
    {
        // Given
        var body = JsonNode.Parse("""
            {"profiles":[
              {"name":"a","path":"/h/a","ui_meta":{"hermes-bots":{"glyph":" 🙂 "}}},
              {"name":"b","path":"/h/b","ui_meta":{"hermes-bots":{"glyph":"  "}}},
              {"name":"c","path":"/h/c","ui_meta":{"hermes-bots":{"glyph":7}}},
              {"name":"d","path":"/h/d"}
            ]}
            """);

        // When
        var glyphs = AgentParse.Directory(body).Agents.ToDictionary(a => a.Name, a => a.Glyph);

        // Then
        Assert.Equal("🙂", glyphs["a"]);
        Assert.Null(glyphs["b"]);
        Assert.Null(glyphs["c"]);
        Assert.Null(glyphs["d"]);
    }

    [Fact]
    public void Given_an_appearance_with_a_glyph_When_the_roster_is_parsed_Then_the_profile_carries_it_and_its_owner_shows_it()
    {
        // Given
        var roster = JsonNode.Parse("""
            {"profiles":[
              {"name":"a","path":"/h/a","ui_meta":{"hermes-bots":{"title":"Alpha","glyph":"x"}}},
              {"name":"b","path":"/h/b","ui_meta":{"hermes-bots":{"title":"Beta"}}}
            ]}
            """);

        // When
        var profiles = GatewaySessionSource.ParseProfiles(roster);
        var a = ChatOwner.Resolve(new SessionRef("a", "s"), profiles, "m", false)!;
        var b = ChatOwner.Resolve(new SessionRef("b", "s"), profiles, "m", false)!;

        // Then
        Assert.Equal("x", profiles.Single(p => p.Name == "a").Glyph);
        Assert.Null(profiles.Single(p => p.Name == "b").Glyph);
        Assert.Equal("x", a.Initial);
        Assert.Equal("B", b.Initial);
    }

    [Fact]
    public void Given_an_agent_with_a_glyph_When_a_group_member_is_resolved_Then_its_face_shows_the_glyph_else_the_profile_letter()
    {
        // Given
        var member = new GroupMember("scribe", "Tower", [], "tower/scribe");
        AgentFacts Agent(string? glyph) => new("scribe", "Scribe", "red", false, null, glyph);
        HostFacts Host(string? glyph) => new("g1", "Tower", false, true, [Agent(glyph)]);

        // When
        var with = GroupResolver.Resolve(member, [Host("🙂")], []);
        var without = GroupResolver.Resolve(member, [Host(null)], []);

        // Then
        Assert.Equal("🙂", with.Initial);
        Assert.Equal("S", without.Initial);
    }
}
