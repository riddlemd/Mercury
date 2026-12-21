using Mercury.Core.Groups;

namespace Mercury.Tests;

public class GroupFileSameContentTests
{
    private const string Text = """
        ---
        group: Studio
        goal: Ship it.
        members:
          - name: Ann
            profile: ann
            machine: Laptop
        ---

        # Rules

        ## Board
        ### Ann
        - Now: drafting
        """;

    private static GroupFile Read(string text, string path = "studio.md") => GroupFileParser.Parse(text, path).Group!;

    [Fact]
    public void Given_a_file_re_read_unchanged_When_compared_Then_it_is_the_same_content_though_a_new_object()
    {
        // Given
        var first = Read(Text);

        // When
        var again = Read(Text);

        // Then
        Assert.False(ReferenceEquals(first, again));
        Assert.True(first.SameContent(again));
    }

    [Fact]
    public void Given_a_changed_body_name_member_or_option_When_compared_Then_it_is_not_the_same_content()
    {
        // Given
        var first = Read(Text);

        // When / Then
        Assert.False(first.SameContent(Read(Text.Replace("- Now: drafting", "- Now: testing"))));
        Assert.False(first.SameContent(Read(Text.Replace("group: Studio", "group: Atelier"))));
        Assert.False(first.SameContent(Read(Text.Replace("machine: Laptop", "machine: Tower"))));
        Assert.False(first.SameContent(Read(Text.Replace("goal: Ship it.", "goal: Ship it.\nleader: Ann"))));
        Assert.False(first.SameContent(null));
    }
}
