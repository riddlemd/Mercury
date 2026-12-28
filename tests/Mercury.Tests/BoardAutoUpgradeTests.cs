using Mercury.Core.Groups.Board;
using Xunit;

namespace Mercury.Tests;

public class BoardAutoUpgradeTests
{
    private static BoardTarget Target(string key) => new(key, key, key, "host", "Host", true, null);
    private static BoardMemberStatus Status(string key, BoardWatchState state) => new(Target(key), state);
    private static BoardStep Step(BoardStepKind kind) => new(kind, kind.ToString());

    [Fact]
    public void Given_an_outdated_member_not_tried_When_due_is_asked_Then_it_is_due_and_marked_tried()
    {
        // Given
        var tried = new HashSet<string>();
        // When
        var due = BoardAutoUpgrade.Due([Status("a", BoardWatchState.Outdated), Status("b", BoardWatchState.Watching)], tried);
        // Then
        Assert.Equal(["a"], due);
        Assert.Contains("a", tried);
    }

    [Fact]
    public void Given_an_outdated_member_already_tried_When_due_is_asked_Then_it_is_not_due_again()
    {
        // Given
        var tried = new HashSet<string> { "a" };
        // When
        var due = BoardAutoUpgrade.Due([Status("a", BoardWatchState.Outdated)], tried);
        // Then
        Assert.Empty(due);
    }

    [Fact]
    public void Given_a_tried_member_that_now_reads_watching_When_it_turns_outdated_later_Then_it_is_due_again()
    {
        // Given
        var tried = new HashSet<string> { "a" };
        BoardAutoUpgrade.Due([Status("a", BoardWatchState.Watching)], tried);
        // When
        var due = BoardAutoUpgrade.Due([Status("a", BoardWatchState.Outdated)], tried);
        // Then
        Assert.Equal(["a"], due);
    }

    [Theory]
    [InlineData(BoardWatchState.Offline)]
    [InlineData(BoardWatchState.Unknown)]
    public void Given_a_tried_member_that_cannot_be_read_When_due_is_asked_Then_it_stays_tried(BoardWatchState state)
    {
        // Given
        var tried = new HashSet<string> { "a" };
        // When
        BoardAutoUpgrade.Due([Status("a", state)], tried);
        // Then
        Assert.Contains("a", tried);
    }

    [Fact]
    public void Given_a_plan_with_mixed_members_When_usable_is_asked_Then_only_members_needing_nothing_from_the_person_stay()
    {
        // Given
        var plan = new BoardPlan(
        [
            new(Target("ok"), [Step(BoardStepKind.CreateJob), Step(BoardStepKind.DeleteJob)], null),
            new(Target("skipped"), [Step(BoardStepKind.CreateJob)], "Paste this member's bot token"),
            new(Target("warned"), [Step(BoardStepKind.CreateJob)], null, Warnings: ["normal account"]),
            new(Target("token"), [Step(BoardStepKind.SetToken), Step(BoardStepKind.CreateJob)], null),
            new(Target("nothing"), [], null),
        ], Removal: false);
        // When
        var usable = BoardAutoUpgrade.Usable(plan);
        // Then
        Assert.NotNull(usable);
        Assert.Equal(["ok"], usable!.Members.Select(m => m.Target.Key));
    }

    [Fact]
    public void Given_a_plan_that_failed_When_usable_is_asked_Then_there_is_nothing_to_run()
    {
        // Given
        var plan = new BoardPlan([new(Target("ok"), [Step(BoardStepKind.CreateJob)], null)], Removal: false) { Error = "board unreachable" };
        // When
        var usable = BoardAutoUpgrade.Usable(plan);
        // Then
        Assert.Null(usable);
    }

    [Fact]
    public void Given_a_removal_plan_When_usable_is_asked_Then_it_is_never_run_automatically()
    {
        // Given
        var plan = new BoardPlan([new(Target("ok"), [Step(BoardStepKind.DeleteJob)], null)], Removal: true);
        // When
        var usable = BoardAutoUpgrade.Usable(plan);
        // Then
        Assert.Null(usable);
    }
}
