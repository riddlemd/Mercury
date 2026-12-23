using Mercury.Core.Groups.Board;

namespace Mercury.Tests;

public class BoardTokenCheckTests
{
    private const string Url = "https://board.example";

    private static MemoryBoardProbe Probe(bool bot = false)
    {
        var probe = new MemoryBoardProbe();
        probe.Accounts["tok-me"] = new BoardAccount(BoardProbeStatus.Ok, bot ? "bot-scribe" : "mia", "Mia", bot);
        return probe;
    }

    [Fact]
    public async Task Given_a_persons_own_token_When_checked_Then_it_is_accepted_and_names_the_account()
    {
        // When
        var verdict = await BoardTokenCheck.RunAsync(Probe(), Url, "7", "tok-me");

        // Then
        Assert.True(verdict.Accept);
        Assert.Equal("mia", verdict.Username);
        Assert.Contains("mia", verdict.Message);
    }

    [Fact]
    public async Task Given_a_bot_accounts_token_When_checked_Then_it_is_refused_so_edits_never_pose_as_a_bot()
    {
        // When
        var verdict = await BoardTokenCheck.RunAsync(Probe(bot: true), Url, "7", "tok-me");

        // Then
        Assert.False(verdict.Accept);
        Assert.Contains("bot", verdict.Message);
    }

    [Fact]
    public async Task Given_a_token_the_board_refuses_When_checked_Then_it_is_refused_with_the_reason()
    {
        // When
        var verdict = await BoardTokenCheck.RunAsync(Probe(), Url, "7", "tok-other");

        // Then
        Assert.False(verdict.Accept);
        Assert.Contains("refused", verdict.Message);
    }

    [Fact]
    public async Task Given_a_board_that_cannot_be_reached_When_checked_Then_the_token_is_not_accepted_and_the_message_says_why()
    {
        // Given
        var probe = Probe();
        probe.Unreachable = "the board didn't answer in time";

        // When
        var verdict = await BoardTokenCheck.RunAsync(probe, Url, "7", "tok-me");

        // Then
        Assert.False(verdict.Accept);
        Assert.Contains("didn't answer in time", verdict.Message);
    }

    [Fact]
    public async Task Given_a_working_token_without_the_user_permission_When_checked_Then_it_is_refused_asking_for_that_permission()
    {
        // Given
        var probe = Probe();
        probe.Accounts["tok-nouser"] = new BoardAccount(BoardProbeStatus.Unreadable, Error: "the token works but can't read its own account");

        // When
        var verdict = await BoardTokenCheck.RunAsync(probe, Url, "7", "tok-nouser");

        // Then
        Assert.False(verdict.Accept);
        Assert.Contains("user", verdict.Message);
    }

    [Fact]
    public async Task Given_a_token_that_cannot_see_the_project_When_checked_Then_it_is_refused_naming_the_project()
    {
        // Given
        var probe = Probe();
        probe.Hidden.Add("tok-me");

        // When
        var verdict = await BoardTokenCheck.RunAsync(probe, Url, "7", "tok-me");

        // Then
        Assert.False(verdict.Accept);
        Assert.Contains("project 7", verdict.Message);
    }

    [Fact]
    public async Task Given_a_project_the_board_will_not_vouch_for_When_checked_Then_the_token_is_accepted_with_a_note()
    {
        // Given
        var probe = Probe();
        probe.ProjectUnknown.Add("tok-me");

        // When
        var verdict = await BoardTokenCheck.RunAsync(probe, Url, "7", "tok-me");

        // Then
        Assert.True(verdict.Accept);
        Assert.Contains("couldn't confirm", verdict.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task Given_no_project_id_When_checked_Then_the_project_is_not_asked(string? project)
    {
        // Given
        var probe = Probe();

        // When
        var verdict = await BoardTokenCheck.RunAsync(probe, Url, project, "tok-me");

        // Then
        Assert.True(verdict.Accept);
        Assert.DoesNotContain(probe.Calls, c => c.Contains("/projects/"));
    }

    [Fact]
    public async Task Given_a_blank_token_When_checked_Then_nothing_is_asked_and_it_is_refused()
    {
        // Given
        var probe = Probe();

        // When
        var verdict = await BoardTokenCheck.RunAsync(probe, Url, "7", "  ");

        // Then
        Assert.False(verdict.Accept);
        Assert.Empty(probe.Calls);
    }

    [Fact]
    public async Task Given_a_token_pasted_with_blanks_around_it_When_checked_Then_the_board_is_asked_with_the_clean_token()
    {
        // When
        var verdict = await BoardTokenCheck.RunAsync(Probe(), Url, "7", "  tok-me\n");

        // Then
        Assert.True(verdict.Accept);
    }

    [Fact]
    public async Task Given_any_verdict_When_its_message_is_read_Then_it_never_holds_the_token()
    {
        // When
        var verdict = await BoardTokenCheck.RunAsync(Probe(), Url, "7", "tok-other-secret");

        // Then
        Assert.DoesNotContain("tok-other-secret", verdict.Message);
    }
}
