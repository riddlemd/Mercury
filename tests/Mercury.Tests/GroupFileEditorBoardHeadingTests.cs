using Mercury.Core.Groups;
using Mercury.Core.Groups.Board;

namespace Mercury.Tests;

public class GroupFileEditorBoardHeadingTests
{
    private static readonly BoardConfig Board = new(BoardKind.Vikunja, "https://board.example", "12", 2, new Dictionary<string, string>());

    private const string Front = "---\ngroup: Studio\nleader: mac/ann\nmembers:\n  - profile: ann\n    machine: mac\n---\n# Rules\n\nBe brief.\n\n";

    // A file already on a task board (the front matter says so) whose Board text is the given body; the other tests start in file mode.
    private static string OnBoard(string boardPart) => GroupFileEditor.SetBoard(Front + boardPart, Board);

    [Fact]
    public void Given_a_lower_case_board_heading_with_a_member_section_When_the_mode_is_saved_Then_the_old_section_is_moved_to_the_notes()
    {
        // Given
        var text = Front + "## board\n### mac/ann\n- Now: a\n";

        // When
        var result = GroupFileEditor.SetBoardMode(text, Board);

        // Then
        Assert.Contains(BoardModeText.OldNotesHeading, result, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_member_heading_inside_a_tilde_fence_under_Board_When_the_mode_is_saved_Then_the_file_is_left_as_it_is()
    {
        // Given
        var text = OnBoard("## Board\n\n~~~\n### mac/ann\n~~~\n");

        // When
        var result = GroupFileEditor.SetBoardMode(text, Board);

        // Then
        Assert.Equal(text, result);
    }

    [Fact]
    public void Given_a_Board_heading_inside_a_fence_and_a_real_one_after_it_When_the_mode_is_saved_Then_only_the_real_one_counts()
    {
        // Given
        var text = Front + "```\n## Board\n```\n\n## Board\n### mac/ann\n- Now: a\n";

        // When
        var result = GroupFileEditor.SetBoardMode(text, Board);

        // Then
        Assert.Contains(BoardModeText.OldNotesHeading, result, StringComparison.Ordinal);
    }
}
