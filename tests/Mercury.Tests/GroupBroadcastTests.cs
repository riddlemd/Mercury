using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Groups;
using Mercury.Core.Settings;
using Mercury.Core.Shell;
using Mercury.Core.Tabs;
using Mercury.Core.Sessions;

namespace Mercury.Tests;

internal static class BroadcastFixtures
{
    public static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_000_000);

    public static MemberView View(string name, MemberState state = MemberState.Idle, string host = "Tower") =>
        new(new GroupMember(name, name.ToLowerInvariant(), host, [], ""), state == MemberState.NotConnected ? null : "g1", host,
            state is MemberState.NotConnected or MemberState.Offline ? null : name.ToLowerInvariant(), name, "red", state, null);

    public static JsonObject User(string text, double at, long row) => new() { ["role"] = "user", ["row_id"] = row, ["timestamp"] = at, ["text"] = text };

    public static JsonObject Reply(string text, double at, long row) => new() { ["role"] = "assistant", ["row_id"] = row, ["timestamp"] = at, ["text"] = text };

    public static List<ChatMessage> Chat(params JsonObject[] rows) => TranscriptBuilder.Build(rows);

    public static double Sec(int s) => T0.ToUnixTimeSeconds() + s;
}

public class GroupBroadcastSendTests
{
    private static readonly MemberView Ann = BroadcastFixtures.View("Ann");
    private static readonly MemberView Bo = BroadcastFixtures.View("Bo");
    private static readonly MemberView Cy = BroadcastFixtures.View("Cy", MemberState.Offline);
    private static readonly MemberView Di = BroadcastFixtures.View("Di", MemberState.NotConnected);

    [Fact]
    public async Task Given_two_online_and_two_offline_members_When_sent_to_all_Then_only_online_get_it_and_the_rest_are_skipped_with_their_reason()
    {
        // Given
        var sentTo = new List<string>();
        Task<string?> Send(MemberView m, string text) { lock (sentTo) sentTo.Add(m.Member.Name + ":" + text); return Task.FromResult<string?>(null); }

        // When
        var record = await GroupBroadcast.SendAsync("Studio", [Ann, Cy, Bo, Di], "Run the build.", mark: false, Send, BroadcastFixtures.T0);

        // Then
        Assert.Equal(["Ann:Run the build.", "Bo:Run the build."], sentTo.Order());
        Assert.Equal([OutcomeKind.Sent, OutcomeKind.Skipped, OutcomeKind.Sent, OutcomeKind.Skipped], record.Outcomes.Select(o => o.Kind));
        Assert.Equal("Tower is offline", record.Outcomes[1].Reason);
        Assert.Equal("not connected in Mercury", record.Outcomes[3].Reason);
        Assert.Equal("Cy, Di", string.Join(", ", record.SkippedNames([Ann, Cy, Bo, Di])));
    }

    [Fact]
    public async Task Given_skipped_and_failed_members_When_the_note_is_written_Then_it_names_each_with_its_reason_and_all_sent_has_no_note()
    {
        // Given
        var failing = BroadcastFixtures.View("Ed");
        var record = await GroupBroadcast.SendAsync("Studio", [Ann, Cy, failing], "x", false, (m, t) => Task.FromResult<string?>(m.Member.Name == "Ed" ? "no chat" : null), BroadcastFixtures.T0);

        // When
        var note = record.Note([Ann, Cy, failing]);

        // Then
        Assert.Equal("Not sent to Cy (Tower is offline). Failed for Ed (no chat).", note);
        Assert.Null((await GroupBroadcast.SendAsync("Studio", [Ann], "x", false, (m, t) => Task.FromResult<string?>(null), BroadcastFixtures.T0)).Note([Ann]));
    }

    [Fact]
    public void Given_no_member_online_When_checked_Then_the_send_is_refused_with_a_reason()
    {
        // When
        var why = GroupBroadcast.CannotSend([Cy, Di], "hello");

        // Then
        Assert.Contains("No member is online", why);
        Assert.Null(GroupBroadcast.CannotSend([Cy, Ann], "hello"));
        Assert.NotNull(GroupBroadcast.CannotSend([Ann], "   "));
        Assert.Equal("This group has no members.", GroupBroadcast.CannotSend([], "hello"));
    }

    [Fact]
    public async Task Given_no_member_online_When_sent_to_all_Then_nothing_is_sent()
    {
        // Given
        var calls = 0;
        Task<string?> Send(MemberView m, string t) { Interlocked.Increment(ref calls); return Task.FromResult<string?>(null); }

        // When
        var progressed = 0;
        var record = await GroupBroadcast.SendAsync("Studio", [Cy, Di], "hello", true, Send, BroadcastFixtures.T0, _ => progressed++);

        // Then
        Assert.Equal((0, 0), (calls, progressed));
        Assert.All(record.Outcomes, o => Assert.Equal(OutcomeKind.Skipped, o.Kind));
    }

    [Fact]
    public async Task Given_the_marker_on_When_sent_Then_each_member_gets_the_prefix_line_and_off_sends_the_text_alone()
    {
        // Given
        var texts = new List<string>();
        Task<string?> Send(MemberView m, string t) { lock (texts) texts.Add(t); return Task.FromResult<string?>(null); }

        // When
        await GroupBroadcast.SendAsync("Studio", [Ann, Bo], "  Hello all  ", true, Send, BroadcastFixtures.T0);
        await GroupBroadcast.SendAsync("Studio", [Ann], "  Hello all \n", false, Send, BroadcastFixtures.T0);

        // Then
        Assert.Equal(["[To all members of Studio]\nHello all", "[To all members of Studio]\nHello all", "Hello all"], texts);
        Assert.Equal("Hello all", GroupBroadcast.Plain("[To all members of Studio]\nHello all"));
        Assert.Equal("Hello all", GroupBroadcast.Plain("Hello all"));
        Assert.Equal("Hello all", GroupBroadcast.Plain("  Hello all  "));
        Assert.Equal("[To all members of Studio never closed", GroupBroadcast.Plain(" [To all members of Studio never closed "));
    }

    [Fact]
    public async Task Given_three_members_one_failing_When_sent_Then_the_sends_run_together_and_each_outcome_is_collected()
    {
        // Given: each send waits until all three have started, so a one-by-one loop would never finish.
        var started = 0;
        var gate = new TaskCompletionSource();
        var cy = BroadcastFixtures.View("Cy");
        async Task<string?> Send(MemberView m, string t)
        {
            if (Interlocked.Increment(ref started) == 3) gate.SetResult();
            await gate.Task;
            if (m.Member.Name == "Bo") return "Bo's chat is open in its own window";
            if (m.Member.Name == "Cy") throw new TimeoutException("gateway timed out");
            return null;
        }

        // When
        var run = GroupBroadcast.SendAsync("Studio", [Ann, Bo, cy], "go", false, Send, BroadcastFixtures.T0);
        var done = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(5)));

        // Then
        Assert.Same(run, done);
        var outcomes = (await run).Outcomes;
        Assert.Equal(OutcomeKind.Sent, outcomes[0].Kind);
        Assert.Equal((OutcomeKind.Failed, "Bo's chat is open in its own window"), (outcomes[1].Kind, outcomes[1].Reason));
        Assert.Equal((OutcomeKind.Failed, "gateway timed out"), (outcomes[2].Kind, outcomes[2].Reason));
    }

    [Fact]
    public async Task Given_a_send_in_flight_When_progress_is_read_Then_online_members_read_Sending_until_each_settles()
    {
        // Given
        var gate = new TaskCompletionSource();
        var seen = new List<OutcomeKind[]>();
        async Task<string?> Send(MemberView m, string t) { await gate.Task; return null; }

        // When
        var run = GroupBroadcast.SendAsync("Studio", [Ann, Cy], "go", false, Send, BroadcastFixtures.T0, r => { lock (seen) seen.Add([.. r.Outcomes.Select(o => o.Kind)]); });
        await Task.Delay(50);
        gate.SetResult();
        await run;

        // Then
        Assert.Equal([OutcomeKind.Sending, OutcomeKind.Skipped], seen[0]);
        Assert.Equal([OutcomeKind.Sent, OutcomeKind.Skipped], seen[^1]);
    }
}

public class GroupBroadcastComposerTests
{
    private static readonly MemberView Ann = BroadcastFixtures.View("Ann");
    private static readonly MemberView Cy = BroadcastFixtures.View("Cy", MemberState.Offline);

    [Fact]
    public void Given_members_When_the_choices_are_listed_Then_All_members_is_last_and_selectable()
    {
        // When
        var choices = GroupComposer.Choices([Ann, Cy]);

        // Then
        Assert.Equal(["ann@Tower", "cy@Tower", GroupBroadcast.AllKey], choices.Select(c => c.Key));
        Assert.All(choices, c => Assert.True(c.Enabled));
        Assert.Equal("All members", choices[^1].Label);
        Assert.Equal(["Ann", "Cy (Tower is offline)"], choices.Take(2).Select(c => c.Label));
        Assert.Equal("Message all members", GroupComposer.Placeholder(GroupBroadcast.AllKey, [Ann, Cy]));
        Assert.Equal("Message Ann", GroupComposer.Placeholder("ann@Tower", [Ann, Cy]));
    }

    [Fact]
    public void Given_a_remembered_choice_When_picked_Then_it_is_kept_and_a_stale_one_falls_back_to_the_first_member()
    {
        Assert.Equal(GroupBroadcast.AllKey, GroupComposer.Pick([Ann, Cy], GroupBroadcast.AllKey));
        Assert.Equal("cy@Tower", GroupComposer.Pick([Ann, Cy], "cy@Tower"));
        Assert.Equal("ann@Tower", GroupComposer.Pick([Ann, Cy], null));
        Assert.Equal("ann@Tower", GroupComposer.Pick([Ann, Cy], "gone@Tower"));
    }

    [Fact]
    public void Given_the_defaults_When_read_Then_marking_broadcasts_is_on_and_saved_in_the_layout_and_listed_in_settings()
    {
        // Given
        var path = Path.Combine(Directory.CreateTempSubdirectory().FullName, "layout.json");
        var store = new ShellLayoutStore(path);
        Assert.True(store.Layout.Collab.MarkBroadcast);

        // When
        store.Update(l => l with { Collab = l.Collab with { MarkBroadcast = false } });

        // Then
        Assert.False(new ShellLayoutStore(path).Layout.Collab.MarkBroadcast);
        Assert.Equal("Mark messages sent from the group", SettingsCatalog.Label("collab-broadcast-mark"));
    }
}

public class GroupBroadcastCardTests
{
    private static BroadcastRecord Record(string sent, int at, params MemberOutcome[] outcomes) => new("b1", BroadcastFixtures.T0.AddSeconds(at), sent, outcomes);

    private static readonly MemberOutcome Sent = new(OutcomeKind.Sent);

    [Fact]
    public void Given_a_sent_broadcast_and_one_answered_member_When_correlated_Then_rows_say_Answered_and_Waiting_and_link_to_the_message()
    {
        // Given
        var ann = BroadcastFixtures.Chat(BroadcastFixtures.User("[To all members of Studio]\nRun it", BroadcastFixtures.Sec(2), 1), BroadcastFixtures.Reply("Done.\nAll green.", BroadcastFixtures.Sec(30), 2));
        var bo = BroadcastFixtures.Chat(BroadcastFixtures.User("[To all members of Studio]\nRun it", BroadcastFixtures.Sec(3), 1));
        var record = Record("[To all members of Studio]\nRun it", 0, Sent, Sent, new MemberOutcome(OutcomeKind.Skipped, "Tower is offline"));

        // When
        var card = Assert.Single(BroadcastCards.Build("Studio", [ann, bo, null], [record]));

        // Then
        Assert.Equal("Run it", card.Text);
        Assert.Equal([BroadcastStatus.Answered, BroadcastStatus.Waiting, BroadcastStatus.Skipped], card.Rows.Select(r => r.Status));
        Assert.Equal("Done.\nAll green.", card.Rows[0].Answer);
        Assert.Equal(new TimelineSource(0, ann[0].Id), card.Rows[0].Link);
        Assert.Equal(new TimelineSource(1, bo[0].Id), card.Rows[1].Link);
        Assert.Equal("Tower is offline", card.Rows[2].Detail);
        Assert.Null(card.Rows[2].Link);
    }

    [Fact]
    public void Given_the_answer_has_several_replies_When_correlated_Then_the_last_text_before_the_next_user_message_is_the_answer()
    {
        // Given
        var ann = BroadcastFixtures.Chat(
            BroadcastFixtures.User("hello", BroadcastFixtures.Sec(1), 1), BroadcastFixtures.Reply("Looking.", BroadcastFixtures.Sec(5), 2), new JsonObject { ["role"] = "tool", ["name"] = "terminal", ["tool_call_id"] = "t1", ["timestamp"] = BroadcastFixtures.Sec(6), ["args"] = new JsonObject { ["command"] = "ls" }, ["content"] = "{}" }, BroadcastFixtures.Reply("Found it.", BroadcastFixtures.Sec(9), 3),
            BroadcastFixtures.User("unrelated", BroadcastFixtures.Sec(60), 4), BroadcastFixtures.Reply("Other answer.", BroadcastFixtures.Sec(70), 5));

        // When
        var card = Assert.Single(BroadcastCards.Build("Studio", [ann], [Record("hello", 0, Sent)]));

        // Then
        Assert.Equal("Found it.", card.Rows[0].Answer);
    }

    [Fact]
    public void Given_the_same_text_sent_earlier_When_correlated_Then_only_the_message_after_the_send_counts()
    {
        // Given
        var ann = BroadcastFixtures.Chat(
            BroadcastFixtures.User("status?", BroadcastFixtures.Sec(-3600), 1), BroadcastFixtures.Reply("Old answer.", BroadcastFixtures.Sec(-3590), 2),
            BroadcastFixtures.User("status?", BroadcastFixtures.Sec(5), 3));

        // When
        var card = Assert.Single(BroadcastCards.Build("Studio", [ann], [Record("status?", 0, Sent)]));

        // Then
        Assert.Equal(BroadcastStatus.Waiting, card.Rows[0].Status);
        Assert.Equal(ann[2].Id, card.Rows[0].Link!.MessageId);
    }

    [Fact]
    public void Given_a_send_that_has_not_reached_the_chat_yet_When_correlated_Then_Sending_and_Failed_show_without_a_link()
    {
        // Given
        var record = Record("hi", 0, new MemberOutcome(OutcomeKind.Sending), new MemberOutcome(OutcomeKind.Failed, "timed out"), Sent);

        // When
        var card = Assert.Single(BroadcastCards.Build("Studio", [null, null, null], [record]));

        // Then
        Assert.Equal([BroadcastStatus.Sending, BroadcastStatus.Failed, BroadcastStatus.Waiting], card.Rows.Select(r => r.Status));
        Assert.Equal("timed out", card.Rows[1].Detail);
    }

    [Fact]
    public void Given_no_record_after_a_reopen_and_the_marked_text_in_two_chats_When_built_Then_one_card_is_rebuilt_with_a_skipped_row_for_the_third()
    {
        // Given
        var text = "[To all members of Studio]\nShip it";
        var ann = BroadcastFixtures.Chat(BroadcastFixtures.User(text, BroadcastFixtures.Sec(0), 1), BroadcastFixtures.Reply("Shipping.", BroadcastFixtures.Sec(20), 2));
        var bo = BroadcastFixtures.Chat(BroadcastFixtures.User(text, BroadcastFixtures.Sec(2), 1));

        // When
        var card = Assert.Single(BroadcastCards.Build("Studio", [ann, bo, BroadcastFixtures.Chat()], []));

        // Then
        Assert.Equal("Ship it", card.Text);
        Assert.Equal([BroadcastStatus.Answered, BroadcastStatus.Waiting, BroadcastStatus.Skipped], card.Rows.Select(r => r.Status));
        Assert.Equal(BroadcastFixtures.T0, card.At);
    }

    [Fact]
    public void Given_identical_unmarked_text_in_two_chats_within_a_short_window_When_built_Then_it_is_one_card_but_a_single_chat_is_not()
    {
        // Given
        var ann = BroadcastFixtures.Chat(BroadcastFixtures.User("plain note", BroadcastFixtures.Sec(0), 1), BroadcastFixtures.User("only me", BroadcastFixtures.Sec(5), 2));
        var bo = BroadcastFixtures.Chat(BroadcastFixtures.User("plain note", BroadcastFixtures.Sec(4), 1));

        // When
        var card = Assert.Single(BroadcastCards.Build("Studio", [ann, bo], []));

        // Then
        Assert.Equal("plain note", card.Text);
    }

    [Fact]
    public void Given_identical_unmarked_text_far_apart_When_built_Then_it_is_not_a_broadcast()
    {
        // Given
        var ann = BroadcastFixtures.Chat(BroadcastFixtures.User("ok", BroadcastFixtures.Sec(0), 1));
        var bo = BroadcastFixtures.Chat(BroadcastFixtures.User("ok", BroadcastFixtures.Sec(3600), 1));

        // When / Then
        Assert.Empty(BroadcastCards.Build("Studio", [ann, bo], []));
    }

    [Fact]
    public void Given_one_marked_message_in_a_single_chat_When_built_Then_it_still_makes_a_card()
    {
        // Given: the other members were offline, so only one chat holds it.
        var ann = BroadcastFixtures.Chat(BroadcastFixtures.User("[To all members of Studio]\nAnyone there?", BroadcastFixtures.Sec(0), 1));

        // When
        var card = Assert.Single(BroadcastCards.Build("Studio", [ann, null], []));

        // Then
        Assert.Equal([BroadcastStatus.Waiting, BroadcastStatus.Skipped], card.Rows.Select(r => r.Status));
    }

    [Fact]
    public void Given_the_same_marked_text_sent_twice_well_apart_When_built_Then_there_are_two_cards()
    {
        // Given
        var t = "[To all members of Studio]\nping";
        var ann = BroadcastFixtures.Chat(BroadcastFixtures.User(t, BroadcastFixtures.Sec(0), 1), BroadcastFixtures.User(t, BroadcastFixtures.Sec(7200), 2));
        var bo = BroadcastFixtures.Chat(BroadcastFixtures.User(t, BroadcastFixtures.Sec(1), 1), BroadcastFixtures.User(t, BroadcastFixtures.Sec(7201), 2));

        // When
        var cards = BroadcastCards.Build("Studio", [ann, bo], []);

        // Then
        Assert.Equal(2, cards.Count);
        Assert.All(cards, c => Assert.Equal([BroadcastStatus.Waiting, BroadcastStatus.Waiting], c.Rows.Select(r => r.Status)));
    }

    [Fact]
    public void Given_a_live_record_and_its_messages_in_the_chats_When_built_Then_they_are_one_card_not_two()
    {
        // Given
        var t = "[To all members of Studio]\nSame";
        var ann = BroadcastFixtures.Chat(BroadcastFixtures.User(t, BroadcastFixtures.Sec(1), 1));
        var bo = BroadcastFixtures.Chat(BroadcastFixtures.User(t, BroadcastFixtures.Sec(2), 1));

        // When
        var cards = BroadcastCards.Build("Studio", [ann, bo], [Record(t, 0, Sent, Sent)]);

        // Then
        Assert.Single(cards);
    }
}

public class GroupBroadcastCardEdgeTests
{
    private static BroadcastRecord Record(string sent, int at, params MemberOutcome[] outcomes) => new("b1", BroadcastFixtures.T0.AddSeconds(at), sent, outcomes);

    private static readonly MemberOutcome Sent = new(OutcomeKind.Sent);

    private static JsonObject Notice(double at, long row) => new()
    {
        ["role"] = "user", ["row_id"] = row, ["timestamp"] = at, ["text"] = "[ASYNC DELEGATION COMPLETE]\n--- RESULT ---\nDone.",
        ["display_kind"] = "async_delegation_complete", ["display_metadata"] = new JsonObject { ["display_text"] = "Subagent Task Completed: x" },
    };

    [Fact]
    public void Given_a_message_a_minute_before_the_send_When_correlated_Then_clock_slack_still_matches_it_but_three_minutes_does_not()
    {
        // Given
        var near = BroadcastFixtures.Chat(BroadcastFixtures.User("hi", BroadcastFixtures.Sec(-60), 1));
        var far = BroadcastFixtures.Chat(BroadcastFixtures.User("hi", BroadcastFixtures.Sec(-180), 1));

        // When
        var card = Assert.Single(BroadcastCards.Build("Studio", [near, far], [Record("hi", 0, Sent, Sent)]));

        // Then
        Assert.Equal(near[0].Id, card.Rows[0].Link!.MessageId);
        Assert.Equal("", card.Rows[1].Link!.MessageId);
    }

    [Fact]
    public void Given_other_text_and_a_repeat_When_correlated_Then_the_first_message_with_the_same_text_is_the_one()
    {
        // Given
        var chat = BroadcastFixtures.Chat(
            BroadcastFixtures.User("something else", BroadcastFixtures.Sec(1), 1), BroadcastFixtures.User("hello", BroadcastFixtures.Sec(2), 2),
            BroadcastFixtures.User("hello", BroadcastFixtures.Sec(4), 3));

        // When
        var card = Assert.Single(BroadcastCards.Build("Studio", [chat], [Record("hello", 0, Sent)]));

        // Then
        Assert.Equal(chat[1].Id, card.Rows[0].Link!.MessageId);
    }

    [Fact]
    public void Given_the_sent_text_echoed_by_the_assistant_When_correlated_Then_only_the_users_message_counts()
    {
        // Given
        var chat = BroadcastFixtures.Chat(BroadcastFixtures.Reply("hello", BroadcastFixtures.Sec(1), 1), BroadcastFixtures.User("hello", BroadcastFixtures.Sec(2), 2));

        // When
        var card = Assert.Single(BroadcastCards.Build("Studio", [chat], [Record("hello", 0, Sent)]));

        // Then
        Assert.Equal(chat[1].Id, card.Rows[0].Link!.MessageId);
    }

    [Fact]
    public void Given_another_bot_relaying_the_same_text_to_two_members_When_built_Then_it_is_not_a_broadcast()
    {
        // Given
        var text = "Message from 🤖 Ann (@ann): please re-run the tests";
        var bo = BroadcastFixtures.Chat(BroadcastFixtures.User(text, BroadcastFixtures.Sec(0), 1));
        var cy = BroadcastFixtures.Chat(BroadcastFixtures.User(text, BroadcastFixtures.Sec(1), 1));

        // When / Then
        Assert.Empty(BroadcastCards.Build("Studio", [null, bo, cy], []));
    }

    [Fact]
    public void Given_a_member_repeating_the_text_and_another_answering_it_When_built_Then_the_card_uses_the_repeat_that_pairs_with_the_other()
    {
        // Given
        var ann = BroadcastFixtures.Chat(BroadcastFixtures.User("ok", BroadcastFixtures.Sec(0), 1), BroadcastFixtures.User("ok", BroadcastFixtures.Sec(10), 2));
        var bo = BroadcastFixtures.Chat(BroadcastFixtures.User("ok", BroadcastFixtures.Sec(12), 1));

        // When
        var card = Assert.Single(BroadcastCards.Build("Studio", [ann, bo], []));

        // Then
        Assert.Equal(ann[1].Id, card.Rows[0].Link!.MessageId);
    }

    [Fact]
    public void Given_two_answers_split_by_a_notice_When_correlated_Then_the_last_answer_wins_and_a_trailing_newline_is_dropped()
    {
        // Given
        var chat = BroadcastFixtures.Chat(
            BroadcastFixtures.User("hello", BroadcastFixtures.Sec(1), 1), BroadcastFixtures.Reply("First answer.", BroadcastFixtures.Sec(5), 2),
            Notice(BroadcastFixtures.Sec(8), 3), BroadcastFixtures.Reply("Second answer.\n", BroadcastFixtures.Sec(9), 4));

        // When
        var card = Assert.Single(BroadcastCards.Build("Studio", [chat], [Record("hello", 0, Sent)]));

        // Then
        Assert.Equal("Second answer.", card.Rows[0].Answer);
    }

    [Fact]
    public void Given_a_reply_still_streaming_When_correlated_Then_the_row_waits()
    {
        // Given
        var chat = BroadcastFixtures.Chat(BroadcastFixtures.User("hello", BroadcastFixtures.Sec(1), 1), BroadcastFixtures.Reply("Working on", BroadcastFixtures.Sec(5), 2));
        chat[1].Pending = true;

        // When
        var card = Assert.Single(BroadcastCards.Build("Studio", [chat], [Record("hello", 0, Sent)]));

        // Then
        Assert.Equal(BroadcastStatus.Waiting, card.Rows[0].Status);
        Assert.Null(card.Rows[0].Answer);
    }

    [Fact]
    public void Given_two_sends_When_built_Then_the_cards_are_oldest_first()
    {
        // Given
        var late = new BroadcastRecord("late", BroadcastFixtures.T0.AddSeconds(100), "later", [Sent]);
        var early = new BroadcastRecord("early", BroadcastFixtures.T0, "earlier", [Sent]);

        // When
        var cards = BroadcastCards.Build("Studio", [null], [late, early]);

        // Then
        Assert.Equal(["early", "late"], cards.Select(c => c.Id));
    }

    [Fact]
    public void Given_a_live_record_When_the_timeline_is_built_Then_its_card_shows_without_any_message_in_the_chats()
    {
        // Given
        var record = new BroadcastRecord("r1", BroadcastFixtures.T0, "hi", [new MemberOutcome(OutcomeKind.Failed, "timed out"), new MemberOutcome(OutcomeKind.Skipped, "Tower is offline")]);
        var members = new[] { new GroupMember("Ann", "ann", "Laptop", [], ""), new GroupMember("Bo", "bo", "Tower", [], "") };

        // When
        var item = Assert.Single(GroupTimeline.Build(members, [null, null], groupName: "Studio", broadcasts: [record]));

        // Then
        Assert.Equal([BroadcastStatus.Failed, BroadcastStatus.Skipped], item.Broadcast!.Rows.Select(r => r.Status));
        Assert.Equal(BroadcastFixtures.T0, item.At);
    }

    [Fact]
    public void Given_a_card_When_a_later_message_of_the_person_ends_the_turn_Then_replies_after_it_belong_to_the_next_message()
    {
        // Given
        var chat = BroadcastFixtures.Chat(
            BroadcastFixtures.User("hello", BroadcastFixtures.Sec(1), 1), BroadcastFixtures.User("next question", BroadcastFixtures.Sec(5), 2), BroadcastFixtures.Reply("Answer to next.", BroadcastFixtures.Sec(9), 3));

        // When
        var card = Assert.Single(BroadcastCards.Build("Studio", [chat], [Record("hello", 0, Sent)]));

        // Then
        Assert.Equal(BroadcastStatus.Waiting, card.Rows[0].Status);
    }
}

public class GroupBroadcastTimelineTests
{
    private static readonly GroupMember Ann = new("Ann", "ann", "Laptop", [], "laptop/ann");
    private static readonly GroupMember Bo = new("Bo", "bo", "Tower", [], "tower/bo");

    [Fact]
    public void Given_a_single_members_own_message_When_the_timeline_is_built_Then_it_is_still_left_out()
    {
        // Given
        var ann = BroadcastFixtures.Chat(BroadcastFixtures.User("just to Ann", BroadcastFixtures.Sec(0), 1), BroadcastFixtures.Reply("ok", BroadcastFixtures.Sec(3), 2));

        // When
        var items = GroupTimeline.Build([Ann, Bo], [ann, null], groupName: "Studio");

        // Then
        Assert.Empty(items);
    }

    [Fact]
    public void Given_a_broadcast_in_both_chats_When_the_timeline_is_built_Then_one_item_carries_the_card_from_the_user()
    {
        // Given
        var t = "[To all members of Studio]\nHello";
        var ann = BroadcastFixtures.Chat(BroadcastFixtures.User(t, BroadcastFixtures.Sec(0), 1));
        var bo = BroadcastFixtures.Chat(BroadcastFixtures.User(t, BroadcastFixtures.Sec(1), 1), BroadcastFixtures.Reply("Hi.", BroadcastFixtures.Sec(9), 2));

        // When
        var item = Assert.Single(GroupTimeline.Build([Ann, Bo], [ann, bo], groupName: "Studio"));

        // Then
        Assert.Equal(-1, item.From);
        Assert.Equal("Hello", item.Text);
        Assert.NotNull(item.Broadcast);
        Assert.Equal([BroadcastStatus.Waiting, BroadcastStatus.Answered], item.Broadcast!.Rows.Select(r => r.Status));
    }
}

public class GroupBroadcastTabsTests
{
    [Fact]
    public void Given_the_group_tab_in_front_When_a_bot_chat_is_fronted_without_activating_Then_the_group_tab_stays_in_front()
    {
        // Given
        var tabs = new TabStore();
        var group = tabs.OpenGroup("studio", "Studio");

        // When
        var (tab, _) = tabs.FrontBotChat("local", "ann", new SessionRef("ann", "s1"), "Bot Chat", activate: false);

        // Then
        Assert.Equal(group.Id, tabs.ActiveId);
        Assert.NotNull(tabs.Find(tab.Id));
        tabs.FrontBotChat("local", "bo", new SessionRef("bo", "s2"), "Bot Chat");
        Assert.NotEqual(group.Id, tabs.ActiveId);
    }
}
