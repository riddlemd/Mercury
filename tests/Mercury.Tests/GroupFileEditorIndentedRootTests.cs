using Mercury.Core.Groups;
using Mercury.Core.Groups.Board;

namespace Mercury.Tests;

public class GroupFileEditorIndentedRootTests
{
    private static readonly BoardConfig Board = new(BoardKind.Vikunja, "https://board.example", "12", 2, new Dictionary<string, string>());

    // Front matter whose keys are all indented: the parser reads it, but no key sits at column 0.
    private const string Indented = "---\n  group: Studio\n  leader: Ann\n  members:\n    - name: Ann\n      profile: ann\n      machine: mac\n---\n# Rules\n\nBe brief.\n";

    [Fact]
    public void Given_front_matter_with_no_column_zero_members_line_When_a_board_is_set_Then_it_refuses_with_an_edit_it_by_hand_message()
    {
        // Given
        Assert.NotNull(GroupFileParser.Parse(Indented, "g.md").Group);

        // When
        var thrown = Record.Exception(() => GroupFileEditor.SetBoard(Indented, Board));

        // Then
        var refusal = Assert.IsType<GroupEditException>(thrown);
        Assert.Contains("by hand", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_front_matter_with_no_column_zero_members_line_When_the_board_mode_is_set_Then_it_refuses_the_same_way()
    {
        // Given / When
        var thrown = Record.Exception(() => GroupFileEditor.SetBoardMode(Indented, Board));

        // Then
        Assert.IsType<GroupEditException>(thrown);
    }
}
