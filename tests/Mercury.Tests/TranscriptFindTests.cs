using System.Text.Json.Nodes;
using Mercury.Core.Chat;

namespace Mercury.Tests;

public class TranscriptFindTests
{
    private static ChatMessage User(string text)
    {
        var m = new ChatMessage { Id = "u" + text.GetHashCode(), Role = ChatRole.User };
        m.Parts.Add(new TextPart { Text = text });
        return m;
    }

    private static ChatMessage Assistant(params ChatPart[] parts)
    {
        var m = new ChatMessage { Id = "a" + parts.GetHashCode(), Role = ChatRole.Assistant };
        m.Parts.AddRange(parts);
        return m;
    }

    private static ToolPart Terminal(string command, string output) => new()
    {
        ToolId = Guid.NewGuid().ToString(),
        Name = "terminal",
        Args = new JsonObject { ["command"] = command }.ToJsonString(),
        Result = new JsonObject { ["output"] = output, ["exit_code"] = 0 }.ToJsonString(),
        Status = ToolStatus.Done,
    };

    [Fact]
    public void Given_matches_in_old_and_new_messages_When_planning_Then_the_oldest_index_is_reported()
    {
        // Given
        var messages = new List<ChatMessage> { User("hello"), Assistant(new TextPart { Text = "Needle in here" }), User("again"), Assistant(new TextPart { Text = "another NEEDLE" }) };

        // When
        var plan = TranscriptFind.Plan(messages, "needle");

        // Then
        Assert.Equal(1, plan.OldestMessage);
        Assert.Equal(2, plan.Messages);
        Assert.Equal("1,3", string.Join(',', plan.Hits));
    }

    [Fact]
    public void Given_no_match_or_an_empty_query_When_planning_Then_nothing_is_drawn_or_opened()
    {
        // Given
        var messages = new List<ChatMessage> { User("hello"), Assistant(new TextPart { Text = "world" }) };

        // When
        var none = TranscriptFind.Plan(messages, "zzz");
        var empty = TranscriptFind.Plan(messages, "");

        // Then
        Assert.Equal(-1, none.OldestMessage);
        Assert.Equal(-1, empty.OldestMessage);
        Assert.Empty(none.Groups);
    }

    [Fact]
    public void Given_a_match_only_in_a_shell_output_When_planning_Then_the_group_and_the_card_open()
    {
        // Given
        var quiet = Terminal("ls", "a.txt");
        var loud = Terminal("make", "build FAILED at step 3");
        var messages = new List<ChatMessage> { Assistant(quiet, loud, new TextPart { Text = "done" }) };

        // When
        var plan = TranscriptFind.Plan(messages, "failed");

        // Then
        Assert.Equal(0, plan.OldestMessage);
        Assert.Contains(loud, plan.Groups);
        Assert.Contains(loud, plan.Details);
        Assert.DoesNotContain(quiet, plan.Groups);
        Assert.DoesNotContain(quiet, plan.Details);
    }

    [Fact]
    public void Given_a_match_in_a_step_title_When_planning_Then_the_group_opens_but_the_card_stays_folded()
    {
        // Given
        var step = Terminal("echo hi", "hi");
        var messages = new List<ChatMessage> { Assistant(step) };
        var title = ToolViews.For(step).Title;

        // When
        var plan = TranscriptFind.Plan(messages, title);

        // Then
        Assert.Contains(step, plan.Groups);
        Assert.DoesNotContain(step, plan.Details);
    }

    [Fact]
    public void Given_a_match_in_the_thought_process_When_planning_Then_the_message_counts()
    {
        // Given
        var messages = new List<ChatMessage> { Assistant(new ReasoningPart { Text = "considering the zebra option" }, new TextPart { Text = "ok" }) };

        // When
        var plan = TranscriptFind.Plan(messages, "zebra");

        // Then
        Assert.Equal(0, plan.OldestMessage);
    }

    [Fact]
    public void Given_a_plan_that_forces_a_step_When_signing_Then_only_that_message_changes()
    {
        // Given
        var step = Terminal("make", "FAILED");
        var touched = Assistant(step);
        var other = Assistant(new TextPart { Text = "x" });
        var plan = TranscriptFind.Plan([touched, other], "failed");

        // When
        var a = plan.Signature(touched);
        var b = plan.Signature(other);

        // Then
        Assert.NotEqual(FindPlan.None.Signature(touched), a);
        Assert.Equal(FindPlan.None.Signature(other), b);
    }

    [Fact]
    public void Given_text_in_different_case_When_checking_contains_Then_it_matches_ignoring_case()
    {
        // Given
        var text = "Straße ÅNGSTRÖM";

        // When
        var found = TranscriptFind.Contains(text, "ångström");

        // Then
        Assert.True(found);
        Assert.False(TranscriptFind.Contains(text, ""));
        Assert.False(TranscriptFind.Contains(null, "x"));
    }

    [Fact]
    public void Given_a_match_only_in_a_prompt_When_planning_Then_that_message_is_found()
    {
        // Given
        var messages = new List<ChatMessage> { User("please find the Zebra"), Assistant(new TextPart { Text = "no" }) };

        // When
        var plan = TranscriptFind.Plan(messages, "zebra");

        // Then
        Assert.Equal(0, plan.OldestMessage);
        Assert.Equal(1, plan.Messages);
    }

    [Fact]
    public void Given_a_title_match_and_a_detail_match_When_signing_Then_the_two_plans_differ()
    {
        // Given
        var step = Terminal("echo hi", "unique-output-text");
        var messages = new List<ChatMessage> { Assistant(step) };
        var title = ToolViews.For(step).Title;

        // When
        var headOnly = TranscriptFind.Plan(messages, title).Signature(messages[0]);
        var withDetail = TranscriptFind.Plan(messages, "unique-output").Signature(messages[0]);

        // Then
        Assert.NotEqual(headOnly, withDetail);
        Assert.NotEqual(FindPlan.None.Signature(messages[0]), headOnly);
    }
}
