using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Groups;
using Mercury.Core.Settings;
using Mercury.Core.Shell;

namespace Mercury.Tests;

internal static class ThreadFixtures
{
    public static readonly GroupMember AnnM = new("Ann", "ann", "Tower", [], "tower/ann");
    public static readonly GroupMember BoM = new("Bo", "bo", "Tower", [], "tower/bo");
    public static readonly GroupMember CyM = new("Cy", "cy", "Tower", [], "tower/cy");
    public static readonly GroupMember[] Members = [AnnM, BoM, CyM];

    public static DateTimeOffset At(int seconds) => DateTimeOffset.FromUnixTimeSeconds(1_000_000 + seconds);

    public static BroadcastRow Answered(int member, int at, string text = "All done.") =>
        new(member, BroadcastStatus.Answered, null, text, new TimelineSource(member, $"u{member}"), At(at));

    public static BroadcastRow Waiting(int member) => new(member, BroadcastStatus.Waiting, null, null, new TimelineSource(member, $"u{member}"), null);

    public static BroadcastRow Failed(int member) => new(member, BroadcastStatus.Failed, "chat is open elsewhere", null, null, null);

    public static BroadcastRow Skipped(int member) => new(member, BroadcastStatus.Skipped, "offline", null, null, null);

    /// <summary>A person's send as the timeline holds it: one row for a single send, a row per member otherwise.</summary>
    public static TimelineItem Send(string id, int at, bool single, params BroadcastRow[] rows)
    {
        var card = new BroadcastCard(id, At(at), $"Message {id}", rows) { Single = single };
        return new TimelineItem(At(at), -1, [.. rows.Select(r => r.Member)], card.Text, null, new TimelineSource(rows[0].Member, "u")) { Broadcast = card };
    }

    public static TimelineItem Letter(int at, int from, int to, string text = "") =>
        new(At(at), from, [to], text.Length > 0 ? text : $"letter {from}>{to} at {at}", null, new TimelineSource(from, $"m{at}"));

    public static GroupThread Only(IEnumerable<GroupThread> threads, string id) => threads.Single(t => t.Id == id);

    public static IEnumerable<string> Kids(GroupThread t) => t.Children.Select(c => c.Kind == ThreadChildKind.Answer ? $"answer:{c.From}" : $"{c.From}>{string.Join(",", c.To)}@{(int)(c.At!.Value - At(0)).TotalSeconds}");

    // End-to-end rows (through GroupTimeline) for the reconstruction tests.
    public static JsonObject User(string text, double at, long row) => new() { ["role"] = "user", ["row_id"] = row, ["timestamp"] = 1_000_000 + at, ["text"] = text };

    public static JsonObject Reply(string text, double at, long row) => new() { ["role"] = "assistant", ["row_id"] = row, ["timestamp"] = 1_000_000 + at, ["text"] = text };

    public static JsonObject Call(string target, string message, double at, string id) => new()
    {
        ["role"] = "tool", ["name"] = "message_agent", ["tool_call_id"] = id, ["timestamp"] = 1_000_000 + at,
        ["args"] = new JsonObject { ["target"] = target, ["message"] = message },
        ["content"] = "{\"status\":\"queued\",\"delivery_id\":\"d-" + id + "\",\"to\":\"@" + target + "\"}",
    };

    public static List<ChatMessage> Chat(params JsonObject[] rows) => TranscriptBuilder.Build(rows);
}

public class GroupSingleSendTests
{
    private static readonly MemberView Ann = BroadcastFixtures.View("Ann");
    private static readonly MemberView Bo = BroadcastFixtures.View("Bo");

    [Fact]
    public async Task Given_the_marker_on_When_one_member_is_messaged_Then_the_text_opens_with_the_via_line_and_off_sends_it_alone()
    {
        // Given
        var texts = new List<string>();
        Task<string?> Send(MemberView m, string t) { texts.Add(m.Member.Name + "|" + t); return Task.FromResult<string?>(null); }

        // When
        var on = await GroupBroadcast.SendOneAsync("Studio", [Ann, Bo], 1, "  Check it  ", true, Send, BroadcastFixtures.T0);
        var off = await GroupBroadcast.SendOneAsync("Studio", [Ann, Bo], 0, " Check it \n", false, Send, BroadcastFixtures.T0);

        // Then
        Assert.Equal(["Bo|[Via Studio group]\nCheck it", "Ann|Check it"], texts);
        Assert.Equal((1, 0), (on.Single, off.Single));
        Assert.Equal([OutcomeKind.Skipped, OutcomeKind.Sent], on.Outcomes.Select(o => o.Kind));
        Assert.Equal("Check it", on.Shown);
    }

    [Fact]
    public async Task Given_a_send_that_fails_or_throws_When_one_member_is_messaged_Then_the_outcome_is_Failed_with_the_reason_and_progress_saw_Sending()
    {
        // Given
        var seen = new List<OutcomeKind>();

        // When
        var failed = await GroupBroadcast.SendOneAsync("Studio", [Ann], 0, "x", true, (m, t) => Task.FromResult<string?>("chat is open elsewhere"), BroadcastFixtures.T0, r => seen.Add(r.Outcomes[0].Kind));
        var thrown = await GroupBroadcast.SendOneAsync("Studio", [Ann], 0, "x", true, (m, t) => throw new TimeoutException("slow"), BroadcastFixtures.T0);

        // Then
        Assert.Equal((OutcomeKind.Failed, "chat is open elsewhere"), (failed.Outcomes[0].Kind, failed.Outcomes[0].Reason));
        Assert.Equal((OutcomeKind.Failed, "slow"), (thrown.Outcomes[0].Kind, thrown.Outcomes[0].Reason));
        Assert.Equal([OutcomeKind.Sending], seen);
    }

    [Fact]
    public void Given_group_lines_When_plain_text_is_read_Then_the_via_line_goes_but_a_look_alike_in_the_persons_words_stays()
    {
        Assert.Equal("Check it", GroupBroadcast.Plain("[Via Studio group]\nCheck it"));
        Assert.Equal("Check it", GroupBroadcast.Plain("  [Via Big Studio group]\n\nCheck it "));
        Assert.Equal("[Via the bridge] is out", GroupBroadcast.Plain("[Via the bridge] is out"));
        Assert.Equal("[Via a\ngroup] broken", GroupBroadcast.Plain("[Via a\ngroup] broken"));
    }

    [Fact]
    public void Given_a_marked_message_in_a_Bot_Chat_When_the_timeline_is_rebuilt_after_a_reopen_Then_it_is_a_single_send_with_its_answer()
    {
        // Given: no record of the send, only the member's Bot Chat.
        var ann = ThreadFixtures.Chat(ThreadFixtures.User("[Via Studio group]\nCheck the build", 100, 1), ThreadFixtures.Reply("Build is green.", 160, 2));

        // When
        var items = GroupTimeline.Build(ThreadFixtures.Members, [ann, null, null], groupName: "Studio");

        // Then
        var item = Assert.Single(items);
        var card = item.Broadcast!;
        Assert.True(card.Single);
        Assert.Equal("Check the build", card.Text);
        var row = Assert.Single(card.Rows);
        Assert.Equal((0, BroadcastStatus.Answered, "Build is green."), (row.Member, row.Status, row.Answer));
        Assert.Equal(ann[0].Id, row.Link!.MessageId);
        Assert.Equal(-1, item.From);
        Assert.Equal([0], item.To);
    }

    [Fact]
    public void Given_two_marked_messages_with_the_same_words_to_two_members_When_rebuilt_Then_each_is_its_own_single_send()
    {
        // Given
        var ann = ThreadFixtures.Chat(ThreadFixtures.User("[Via Studio group]\nStatus?", 100, 1));
        var bo = ThreadFixtures.Chat(ThreadFixtures.User("[Via Studio group]\nStatus?", 101, 1));

        // When
        var cards = GroupTimeline.Build(ThreadFixtures.Members, [ann, bo, null], groupName: "Studio").Select(i => i.Broadcast!).ToList();

        // Then
        Assert.Equal(2, cards.Count);
        Assert.All(cards, c => Assert.True(c.Single));
        Assert.Equal([0, 1], cards.Select(c => c.Rows.Single().Member));
    }

    [Fact]
    public void Given_a_user_message_without_a_marker_and_without_a_send_record_When_rebuilt_Then_it_stays_out()
    {
        // Given
        var ann = ThreadFixtures.Chat(ThreadFixtures.User("Check the build", 100, 1), ThreadFixtures.Reply("Green.", 120, 2));
        var bo = ThreadFixtures.Chat(ThreadFixtures.User("[Via Other group]\nSomeone else's group", 100, 1));

        // When
        var items = GroupTimeline.Build(ThreadFixtures.Members, [ann, bo, null], groupName: "Studio");

        // Then
        Assert.Empty(items);
    }

    [Fact]
    public void Given_a_session_send_record_without_a_marker_When_built_Then_the_message_is_found_by_its_text_and_is_a_single_send()
    {
        // Given: the marker was off; this run's record knows the send.
        var ann = ThreadFixtures.Chat(ThreadFixtures.User("Check the build", 100, 1), ThreadFixtures.Reply("Green.", 140, 2));
        var record = new BroadcastRecord("r1", ThreadFixtures.At(99), "Check the build", [new(OutcomeKind.Sent), new(OutcomeKind.Skipped, "not addressed"), new(OutcomeKind.Skipped, "not addressed")]) { Single = 0 };

        // When
        var items = GroupTimeline.Build(ThreadFixtures.Members, [ann, null, null], groupName: "Studio", broadcasts: [record]);

        // Then
        var card = Assert.Single(items).Broadcast!;
        var row = Assert.Single(card.Rows);
        Assert.True(card.Single);
        Assert.Equal((BroadcastStatus.Answered, "Green."), (row.Status, row.Answer));
    }

    [Fact]
    public void Given_a_single_send_that_failed_When_built_Then_the_card_has_one_Failed_row_with_the_reason()
    {
        // Given
        var record = new BroadcastRecord("r1", ThreadFixtures.At(99), "Check", [new(OutcomeKind.Skipped, "not addressed"), new(OutcomeKind.Failed, "boom"), new(OutcomeKind.Skipped, "not addressed")]) { Single = 1 };

        // When
        var card = Assert.Single(GroupTimeline.Build(ThreadFixtures.Members, [null, null, null], groupName: "Studio", broadcasts: [record])).Broadcast!;

        // Then
        var row = Assert.Single(card.Rows);
        Assert.Equal((1, BroadcastStatus.Failed, "boom"), (row.Member, row.Status, row.Detail));
    }

    [Fact]
    public void Given_the_old_saved_setting_value_When_the_layout_is_read_Then_it_is_still_honored_and_the_row_has_its_new_name()
    {
        // Given: a layout.json written before the rename holds the setting under its old key.
        var dir = Directory.CreateTempSubdirectory().FullName;
        var path = Path.Combine(dir, "layout.json");
        File.WriteAllText(path, "{\"Collab\":{\"MarkBroadcast\":false}}");

        // When
        var reread = new ShellLayoutStore(path);

        // Then
        Assert.False(reread.Layout.Collab.MarkBroadcast);
        Assert.Equal("Mark messages sent from the group", SettingsCatalog.Label("collab-broadcast-mark"));
    }
}

public class GroupThreadTests
{
    [Fact]
    public void Given_a_send_to_one_member_and_letters_around_it_When_threaded_Then_only_letters_in_the_window_between_involved_members_attach()
    {
        // Given: Ann answers at 1000; the wrap-up grace runs to 1120.
        var items = new List<TimelineItem>
        {
            ThreadFixtures.Letter(50, 0, 1, "before the send"),
            ThreadFixtures.Send("s1", 100, true, ThreadFixtures.Answered(0, 1000)),
            ThreadFixtures.Letter(200, 0, 1),
            ThreadFixtures.Letter(300, 1, 0),
            ThreadFixtures.Letter(1100, 1, 0, "wrap-up inside the grace"),
            ThreadFixtures.Letter(1200, 1, 0, "after the grace"),
        };

        // When
        var threads = GroupThreads.Build(items);

        // Then
        var s1 = ThreadFixtures.Only(threads, "s1");
        Assert.Equal(["0>1@200", "1>0@300", "answer:0", "1>0@1100"], ThreadFixtures.Kids(s1));
        var unexplained = threads.Where(t => !t.FromPerson).SelectMany(t => new[] { t.Text }.Concat(t.Children.Select(c => c.Text))).ToList();
        Assert.Equal(["before the send", "after the grace"], unexplained);
    }

    [Fact]
    public void Given_involvement_spreading_When_threaded_Then_a_letter_from_a_newly_involved_member_attaches_but_one_before_it_does_not()
    {
        // Given: Ann is asked; Bo is pulled in at 200; Bo then asks Cy at 300. Bo→Cy at 150 (Bo not involved yet) is not part of it.
        var items = new List<TimelineItem>
        {
            ThreadFixtures.Send("s1", 100, true, ThreadFixtures.Waiting(0)),
            ThreadFixtures.Letter(150, 1, 2, "early"),
            ThreadFixtures.Letter(200, 0, 1),
            ThreadFixtures.Letter(300, 1, 2, "spread"),
            ThreadFixtures.Letter(400, 2, 1, "reply"),
        };

        // When
        var threads = GroupThreads.Build(items);

        // Then
        Assert.Equal(["0>1@200", "1>2@300", "2>1@400"], ThreadFixtures.Kids(ThreadFixtures.Only(threads, "s1")));
        var early = Assert.Single(threads, t => !t.FromPerson);
        Assert.Equal("early", early.Text);
    }

    [Fact]
    public void Given_two_overlapping_sends_to_the_same_member_When_a_letter_could_belong_to_both_Then_the_newer_send_gets_it()
    {
        // Given
        var items = new List<TimelineItem>
        {
            ThreadFixtures.Send("old", 100, true, ThreadFixtures.Waiting(0)),
            ThreadFixtures.Send("new", 150, true, ThreadFixtures.Waiting(0)),
            ThreadFixtures.Letter(200, 0, 1),
        };

        // When
        var threads = GroupThreads.Build(items);

        // Then
        Assert.Empty(ThreadFixtures.Only(threads, "old").Children);
        Assert.Equal(["0>1@200"], ThreadFixtures.Kids(ThreadFixtures.Only(threads, "new")));
    }

    [Fact]
    public void Given_two_overlapping_sends_to_different_members_When_letters_arrive_Then_each_goes_to_the_send_whose_involved_set_holds_the_sender()
    {
        // Given: old → Ann, new → Bo (the newer send). Ann→Cy belongs to old; Bo→Ann (sender Bo) to new, though old also reaches Ann.
        var items = new List<TimelineItem>
        {
            ThreadFixtures.Send("old", 100, true, ThreadFixtures.Waiting(0)),
            ThreadFixtures.Send("new", 150, true, ThreadFixtures.Waiting(1)),
            ThreadFixtures.Letter(200, 0, 2, "from ann"),
            ThreadFixtures.Letter(210, 1, 0, "from bo"),
        };

        // When
        var threads = GroupThreads.Build(items);

        // Then
        Assert.Equal(["0>2@200"], ThreadFixtures.Kids(ThreadFixtures.Only(threads, "old")));
        Assert.Equal(["1>0@210"], ThreadFixtures.Kids(ThreadFixtures.Only(threads, "new")));
    }

    [Fact]
    public void Given_a_letter_whose_sender_is_in_an_older_send_and_only_its_recipient_in_a_newer_one_When_threaded_Then_the_sender_wins()
    {
        // Given: old → Ann; new → Bo. Ann→Bo: the sender is in old (rank by sender), the recipient in new.
        var items = new List<TimelineItem>
        {
            ThreadFixtures.Send("old", 100, true, ThreadFixtures.Waiting(0)),
            ThreadFixtures.Send("new", 150, true, ThreadFixtures.Waiting(1)),
            ThreadFixtures.Letter(200, 0, 1),
        };

        // When
        var threads = GroupThreads.Build(items);

        // Then
        Assert.Equal(["0>1@200"], ThreadFixtures.Kids(ThreadFixtures.Only(threads, "old")));
        Assert.Empty(ThreadFixtures.Only(threads, "new").Children);
    }

    [Fact]
    public void Given_a_letter_when_no_send_explains_it_When_threaded_Then_it_opens_a_bot_only_thread_that_later_letters_between_the_same_members_join()
    {
        // Given
        var items = new List<TimelineItem>
        {
            ThreadFixtures.Letter(100, 0, 1, "first"),
            ThreadFixtures.Letter(160, 1, 0, "back"),
            ThreadFixtures.Letter(220, 0, 1, "again"),
            ThreadFixtures.Letter(100 + 3 * 3600, 0, 1, "hours later"),
        };

        // When
        var threads = GroupThreads.Build(items);

        // Then
        Assert.Equal(2, threads.Count);
        var first = threads[0];
        Assert.False(first.FromPerson);
        Assert.Equal((0, "first"), (first.From, first.Text));
        Assert.Equal([1], first.To);
        Assert.Equal(["1>0@160", "0>1@220"], ThreadFixtures.Kids(first));
        Assert.All(first.Children, c => Assert.True(c.Inferred));
        Assert.Equal("hours later", threads[1].Text);
    }

    [Fact]
    public void Given_a_letter_from_outside_to_a_member_the_send_reached_When_threaded_Then_it_attaches_and_pulls_its_sender_in()
    {
        // Given: Ann is asked; Cy writes to Ann (Cy is not involved yet), then Cy writes to Bo: Cy is in the thread now.
        var items = new List<TimelineItem>
        {
            ThreadFixtures.Send("s1", 100, true, ThreadFixtures.Waiting(0)),
            ThreadFixtures.Letter(200, 2, 0, "from outside"),
            ThreadFixtures.Letter(300, 2, 1, "outsider asks a third member"),
        };

        // When
        var threads = GroupThreads.Build(items);

        // Then
        Assert.Equal(["2>0@200", "2>1@300"], ThreadFixtures.Kids(ThreadFixtures.Only(threads, "s1")));
        Assert.Single(threads);
    }

    [Fact]
    public void Given_two_unexplained_exchanges_between_different_pairs_close_in_time_When_threaded_Then_each_is_its_own_thread()
    {
        // Given: members 0 and 1 talk; members 3 and 4 talk, at the same time.
        var items = new List<TimelineItem> { ThreadFixtures.Letter(100, 0, 1), ThreadFixtures.Letter(110, 3, 4), ThreadFixtures.Letter(120, 1, 0), ThreadFixtures.Letter(130, 4, 3) };

        // When
        var threads = GroupThreads.Build(items);

        // Then
        Assert.Equal(2, threads.Count);
        Assert.Equal(["1>0@120"], ThreadFixtures.Kids(threads[0]));
        Assert.Equal(["4>3@130"], ThreadFixtures.Kids(threads[1]));
    }

    [Fact]
    public void Given_a_send_still_going_out_When_no_member_is_busy_Then_the_thread_is_already_Working()
    {
        // Given
        var sending = new BroadcastRow(0, BroadcastStatus.Sending, null, null, null, null);
        var items = new List<TimelineItem> { ThreadFixtures.Send("s1", 0, true, sending) };

        // When
        var s1 = ThreadFixtures.Only(GroupThreads.Build(items, []), "s1");

        // Then
        Assert.Equal(ThreadStatus.Working, s1.Status);
    }

    [Fact]
    public void Given_a_bot_exchange_between_other_members_When_a_send_is_open_Then_it_stays_its_own_thread()
    {
        // Given: Ann is asked; Bo and Cy talk on their own.
        var items = new List<TimelineItem> { ThreadFixtures.Send("s1", 100, true, ThreadFixtures.Waiting(0)), ThreadFixtures.Letter(200, 1, 2) };

        // When
        var threads = GroupThreads.Build(items);

        // Then
        Assert.Empty(ThreadFixtures.Only(threads, "s1").Children);
        Assert.Equal(2, threads.Count);
    }

    [Fact]
    public void Given_threads_When_children_are_read_Then_answers_are_not_inferred_and_letters_are_and_children_run_in_time_order()
    {
        // Given
        var items = new List<TimelineItem>
        {
            ThreadFixtures.Send("s1", 100, false, ThreadFixtures.Answered(0, 500, "A"), ThreadFixtures.Answered(1, 300, "B")),
            ThreadFixtures.Letter(400, 0, 1),
        };

        // When
        var s1 = ThreadFixtures.Only(GroupThreads.Build(items), "s1");

        // Then
        Assert.Equal(["answer:1", "0>1@400", "answer:0"], ThreadFixtures.Kids(s1));
        Assert.Equal([false, true, false], s1.Children.Select(c => c.Inferred));
        Assert.Equal(("B", "A"), (s1.Children[0].Text, s1.Children[2].Text));
        Assert.Equal((1, 2), (s1.BotMessages, s1.Replies));
    }

    [Fact]
    public void Given_every_recipient_answered_When_threaded_Then_the_thread_is_Done_with_the_time_from_the_root_to_the_last_child()
    {
        // Given
        var items = new List<TimelineItem>
        {
            ThreadFixtures.Send("s1", 0, true, ThreadFixtures.Answered(0, 1080)),
            ThreadFixtures.Letter(60, 0, 1),
        };

        // When
        var s1 = ThreadFixtures.Only(GroupThreads.Build(items), "s1");

        // Then
        Assert.Equal((ThreadStatus.Done, TimeSpan.FromSeconds(1080)), (s1.Status, s1.Duration));
        Assert.Equal("Done · 18 min", s1.StatusLabel);
        Assert.Equal((1, 1), (s1.Asked, s1.Answered));
    }

    [Fact]
    public void Given_one_of_two_answered_When_a_member_is_busy_Then_Working_with_the_tally_and_otherwise_Waiting_for_answer()
    {
        // Given
        var items = new List<TimelineItem> { ThreadFixtures.Send("s1", 0, false, ThreadFixtures.Answered(0, 300), ThreadFixtures.Waiting(1), ThreadFixtures.Skipped(2)) };

        // When
        var working = ThreadFixtures.Only(GroupThreads.Build(items, [1]), "s1");
        var waiting = ThreadFixtures.Only(GroupThreads.Build(items, []), "s1");

        // Then
        Assert.Equal((ThreadStatus.Working, "Working · 1 of 2 answered"), (working.Status, working.StatusLabel));
        Assert.Equal((ThreadStatus.Waiting, "Waiting for answer"), (waiting.Status, waiting.StatusLabel));
        Assert.Equal((2, 1), (working.Asked, working.Answered));
    }

    [Fact]
    public void Given_a_single_send_still_unanswered_When_a_member_pulled_in_by_it_is_busy_Then_it_is_Working_without_a_tally()
    {
        // Given: Ann is asked, passes it to Bo, who is the busy one.
        var items = new List<TimelineItem> { ThreadFixtures.Send("s1", 0, true, ThreadFixtures.Waiting(0)), ThreadFixtures.Letter(30, 0, 1) };

        // When
        var threads = GroupThreads.Build(items, [1]);

        // Then
        var s1 = ThreadFixtures.Only(threads, "s1");
        Assert.Equal((ThreadStatus.Working, "Working"), (s1.Status, s1.StatusLabel));
        Assert.Equal(ThreadStatus.Waiting, ThreadFixtures.Only(GroupThreads.Build(items, [2]), "s1").Status);
    }

    [Fact]
    public void Given_sends_that_went_nowhere_When_threaded_Then_all_failed_is_Failed_all_skipped_is_Skipped_and_a_mix_with_an_answer_is_Done()
    {
        // Given
        var items = new List<TimelineItem>
        {
            ThreadFixtures.Send("failed", 0, true, ThreadFixtures.Failed(0)),
            ThreadFixtures.Send("skipped", 10, false, ThreadFixtures.Skipped(0), ThreadFixtures.Skipped(1)),
            ThreadFixtures.Send("mixed", 20, false, ThreadFixtures.Answered(0, 50), ThreadFixtures.Failed(1), ThreadFixtures.Skipped(2)),
        };

        // When
        var threads = GroupThreads.Build(items);

        // Then
        Assert.Equal((ThreadStatus.Failed, "Failed"), (ThreadFixtures.Only(threads, "failed").Status, ThreadFixtures.Only(threads, "failed").StatusLabel));
        Assert.Equal(ThreadStatus.Skipped, ThreadFixtures.Only(threads, "skipped").Status);
        Assert.Equal(ThreadStatus.Done, ThreadFixtures.Only(threads, "mixed").Status);
        Assert.Equal(2, ThreadFixtures.Only(threads, "mixed").Asked);
    }

    [Fact]
    public void Given_a_failed_send_When_a_letter_follows_Then_it_does_not_attach_to_it()
    {
        // Given
        var items = new List<TimelineItem> { ThreadFixtures.Send("failed", 0, true, ThreadFixtures.Failed(0)), ThreadFixtures.Letter(20, 0, 1) };

        // When
        var threads = GroupThreads.Build(items);

        // Then
        Assert.Empty(ThreadFixtures.Only(threads, "failed").Children);
    }

    [Fact]
    public void Given_older_finished_threads_a_working_one_and_the_newest_When_threaded_Then_only_the_newest_and_the_unfinished_start_open()
    {
        // Given
        var items = new List<TimelineItem>
        {
            ThreadFixtures.Send("done-old", 0, true, ThreadFixtures.Answered(0, 100)),
            ThreadFixtures.Send("working", 1000, true, ThreadFixtures.Waiting(1)),
            ThreadFixtures.Send("waiting", 2000, true, ThreadFixtures.Waiting(2)),
            ThreadFixtures.Send("done-mid", 3000, true, ThreadFixtures.Answered(0, 3100)),
            ThreadFixtures.Send("newest", 4000, true, ThreadFixtures.Answered(0, 4100)),
        };

        // When
        var threads = GroupThreads.Build(items, [1]);

        // Then
        Assert.Equal(["done-old", "working", "waiting", "done-mid", "newest"], threads.Select(t => t.Id));
        Assert.Equal([false, true, true, false, true], threads.Select(t => t.OpenByDefault));
        Assert.Equal(ThreadStatus.Working, threads[1].Status);
    }

    [Fact]
    public void Given_a_collapsed_thread_When_summarised_Then_it_counts_replies_and_bot_messages_with_the_right_plural()
    {
        // Given
        var items = new List<TimelineItem>
        {
            ThreadFixtures.Send("two", 0, false, ThreadFixtures.Answered(0, 100), ThreadFixtures.Answered(1, 110)),
            ThreadFixtures.Letter(50, 0, 1),
            ThreadFixtures.Send("one", 1000, true, ThreadFixtures.Answered(2, 1100)),
            ThreadFixtures.Send("none", 2000, true, ThreadFixtures.Waiting(2)),
        };

        // When
        var threads = GroupThreads.Build(items);

        // Then
        Assert.Equal("2 replies, 1 bot-to-bot message", ThreadFixtures.Only(threads, "two").Summary);
        Assert.Equal("1 reply", ThreadFixtures.Only(threads, "one").Summary);
        Assert.Equal("no replies yet", ThreadFixtures.Only(threads, "none").Summary);
    }

    [Fact]
    public void Given_durations_When_worded_Then_they_read_as_minutes_hours_and_days()
    {
        Assert.Equal("under a minute", GroupThreads.DurationText(TimeSpan.FromSeconds(59)));
        Assert.Equal("1 min", GroupThreads.DurationText(TimeSpan.FromSeconds(60)));
        Assert.Equal("59 min", GroupThreads.DurationText(TimeSpan.FromMinutes(59.9)));
        Assert.Equal("1 h", GroupThreads.DurationText(TimeSpan.FromMinutes(60)));
        Assert.Equal("2 h 5 min", GroupThreads.DurationText(TimeSpan.FromMinutes(125)));
        Assert.Equal("2 d", GroupThreads.DurationText(TimeSpan.FromHours(49)));
    }

    [Fact]
    public void Given_message_agent_calls_When_the_timeline_is_threaded_end_to_end_Then_the_marked_send_owns_the_bot_to_bot_letter_and_the_answer()
    {
        // Given: the person asks Ann; Ann hands the work to Bo; Ann answers.
        var ann = ThreadFixtures.Chat(
            ThreadFixtures.User("[Via Studio group]\nCheck the preview", 100, 1),
            ThreadFixtures.Call("tower/bo", "Run the smoke test.", 110, "c1"),
            ThreadFixtures.Reply("Bo ran it: all green.", 500, 3));
        var bo = ThreadFixtures.Chat(ThreadFixtures.User("Message from 🤖 Ann (@ann): Run the smoke test.", 112, 1));

        // When
        var items = GroupTimeline.Build(ThreadFixtures.Members, [ann, bo, null], groupName: "Studio");
        var threads = GroupThreads.Build(items);

        // Then
        var thread = Assert.Single(threads);
        Assert.True(thread.FromPerson);
        Assert.False(thread.AllMembers);
        Assert.Equal([0], thread.To);
        Assert.Equal("Check the preview", thread.Text);
        Assert.Equal([ThreadChildKind.Message, ThreadChildKind.Answer], thread.Children.Select(c => c.Kind));
        Assert.Equal(0, thread.Children[0].From);
        Assert.Equal([1], thread.Children[0].To);
        Assert.Equal(ThreadStatus.Done, thread.Status);
        var letter = thread.Children[0];
        Assert.Equal(1, letter.Item!.Delivered!.Member);
        Assert.NotNull(letter.Item.Letter);
    }

    [Fact]
    public void Given_a_refused_message_among_others_When_threaded_Then_only_a_thread_of_refusals_is_Failed()
    {
        // Given
        var refused = ThreadFixtures.Call("tower/bo", "Please review.", 100, "c1");
        refused["content"] = "{\"error\":\"no such agent\",\"reason\":\"unknown_target\"}";
        var onlyRefused = GroupTimeline.Build(ThreadFixtures.Members, [ThreadFixtures.Chat(refused), null, null]);
        var mixed = GroupTimeline.Build(ThreadFixtures.Members, [ThreadFixtures.Chat(refused, ThreadFixtures.Call("tower/bo", "Retrying.", 130, "c2")), null, null]);

        // When
        var alone = Assert.Single(GroupThreads.Build(onlyRefused));
        var both = Assert.Single(GroupThreads.Build(mixed));

        // Then
        Assert.Equal(ThreadStatus.Failed, alone.Status);
        Assert.Equal(ThreadStatus.Waiting, both.Status);
        Assert.Single(both.Children);
    }

    [Fact]
    public void Given_a_queued_message_with_no_send_When_threaded_Then_the_bot_only_thread_is_Waiting_or_Working_by_who_is_busy()
    {
        // Given
        var ann = ThreadFixtures.Chat(ThreadFixtures.Call("tower/bo", "Please review.", 100, "c1"));
        var items = GroupTimeline.Build(ThreadFixtures.Members, [ann, null, null]);

        // When
        var idle = Assert.Single(GroupThreads.Build(items, []));
        var busy = Assert.Single(GroupThreads.Build(items, [1]));

        // Then
        Assert.Equal((false, ThreadStatus.Waiting), (idle.FromPerson, idle.Status));
        Assert.Equal(ThreadStatus.Working, busy.Status);
        Assert.NotNull(idle.Letter!.Letter);
    }
}
