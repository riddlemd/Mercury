using Mercury.Core.Groups;
using Mercury.Core.Settings;
using Mercury.Core.Shell;

namespace Mercury.Tests;

public class MessageKindsTests
{
    [Theory]
    [InlineData("Thanks, got it!")]
    [InlineData("Sounds good, closing this out.")]
    [InlineData("Agreed")]
    [InlineData("Great, thanks")]
    [InlineData("You're welcome, ping me if you need anything.")]
    [InlineData("Thanks, will review")]
    [InlineData("👍")]
    [InlineData("🙏🙏")]
    [InlineData("Message from 🤖 kHost (mac) (@khost-mac): Thanks!")]
    [InlineData("[Via Studio group]\nthank you")]
    [InlineData("[To all members of Studio]\nSounds good")]
    public void Given_a_short_message_with_no_work_When_classified_Then_it_is_an_Ack(string text)
    {
        // When
        var verdict = MessageKinds.Classify(text);

        // Then
        Assert.Equal(MessageKind.Ack, verdict!.Kind);
        Assert.NotEmpty(verdict.Why);
    }

    [Theory]
    [InlineData("Build clean · unit 4960 pass · view-anchor 43 PASS / 5 FAIL")]
    [InlineData("Windows: 5 FAIL, 43 pass")]
    [InlineData("Failed: 3 of the checks")]
    [InlineData("Fixed in 0690fe5")]
    [InlineData("Suggest phase-a first; I'll rebase my 253 on top.")]
    [InlineData("Output:\n```\nok\n```")]
    [InlineData("Saved the log to ~/logs/run.txt")]
    [InlineData("Done:\n- built the app\n- ran the checks")]
    public void Given_findings_When_classified_Then_it_is_a_Result(string text)
    {
        Assert.Equal(MessageKind.Result, MessageKinds.Classify(text)!.Kind);
    }

    [Theory]
    [InlineData("Run the view-anchor check 3× on Windows and send the FAIL lines.")]
    [InlineData("Please run the tests on the Windows build")]
    [InlineData("Can you check the build?")]
    [InlineData("Is it merged yet?")]
    [InlineData("Build phase-a (0690fe5), run unit tests + 4 self-checks, send results to the lead.")]
    [InlineData("Thanks. Please review the diff")]
    public void Given_an_ask_When_classified_Then_it_is_a_Request(string text)
    {
        Assert.Equal(MessageKind.Request, MessageKinds.Classify(text)!.Kind);
    }

    [Theory]
    [InlineData("Can't fetch phase-a: auth failed.")]
    [InlineData("I'm blocked on the token")]
    [InlineData("Waiting on your review")]
    [InlineData("Got an error from the gateway")]
    [InlineData("Unable to reach the Windows machine")]
    public void Given_stuck_work_When_classified_Then_it_is_a_Blocker(string text)
    {
        Assert.Equal(MessageKind.Blocker, MessageKinds.Classify(text)!.Kind);
    }

    [Fact]
    public void Given_thanks_with_a_number_in_it_When_classified_Then_the_thanks_wins_over_a_bare_number()
    {
        Assert.Equal(MessageKind.Ack, MessageKinds.Classify("Great, thanks 👍 talk at 10:30")!.Kind);
        Assert.Equal(MessageKind.Result, MessageKinds.Classify("Talk at 10:30")!.Kind);
    }

    [Fact]
    public void Given_no_errors_When_classified_Then_the_word_errors_alone_is_not_a_blocker()
    {
        // Given: "0 errors" is a finding, not a problem.
        // When
        var verdict = MessageKinds.Classify("Build clean, 0 errors, 12 passed");

        // Then
        Assert.Equal(MessageKind.Result, verdict!.Kind);
    }

    [Fact]
    public void Given_long_free_text_When_classified_Then_it_is_not_an_Ack()
    {
        // Given: well over 200 characters, no ask, no numbers.
        var text = "We talked the approach through at length and the general feeling is that the structure should stay as it is for now, since nothing about it has hurt us so far and every alternative carries costs that nobody here has measured yet and may never need to.";
        Assert.True(text.Length > MessageKinds.AckMaxChars);

        // When
        var verdict = MessageKinds.Classify(text);

        // Then
        Assert.Equal(MessageKind.Result, verdict!.Kind);
    }

    [Fact]
    public void Given_a_message_just_under_and_just_over_the_limit_When_classified_Then_only_the_short_one_is_an_Ack()
    {
        // Given
        var under = string.Join(' ', Enumerable.Repeat("fine", 50))[..(MessageKinds.AckMaxChars - 1)];
        var exactly = under + "x";
        var over = under + "xx";

        // Then
        Assert.Equal(MessageKind.Ack, MessageKinds.Classify(under)!.Kind);
        Assert.Equal(MessageKind.Result, MessageKinds.Classify(exactly)!.Kind);
        Assert.Equal(MessageKind.Result, MessageKinds.Classify(over)!.Kind);
    }

    [Fact]
    public void Given_a_near_copy_of_the_previous_message_When_classified_Then_it_is_an_Ack_even_though_it_reports_numbers()
    {
        // Given
        const string first = "Build clean, 4960 pass, view-anchor 43 PASS / 5 FAIL.";

        // When
        var alone = MessageKinds.Classify(first);
        var again = MessageKinds.Classify("build clean: 4960 pass; view-anchor 43 PASS / 5 FAIL", first);
        var different = MessageKinds.Classify("Build clean, 4961 pass, view-anchor 44 PASS / 4 FAIL, new run.", "Release notes are drafted and ready for the team to read and comment on");

        // Then
        Assert.Equal(MessageKind.Result, alone!.Kind);
        Assert.Equal(MessageKind.Ack, again!.Kind);
        Assert.Contains("before", again.Why, StringComparison.Ordinal);
        Assert.Equal(MessageKind.Result, different!.Kind);
    }

    [Fact]
    public void Given_a_long_message_that_says_thanks_When_classified_Then_it_is_still_not_an_Ack()
    {
        // Given: the thanks is the smallest part of it
        var text = "Thanks. " + string.Join(' ', Enumerable.Repeat("the nightly build keeps going green on every machine we own", 5));

        // Then
        Assert.True(text.Length > MessageKinds.AckMaxChars);
        Assert.Equal(MessageKind.Result, MessageKinds.Classify(text)!.Kind);
    }

    [Fact]
    public void Given_the_documented_limits_When_read_Then_an_ack_is_under_200_characters()
    {
        Assert.Equal(200, MessageKinds.AckMaxChars);
    }

    [Fact]
    public void Given_two_texts_When_compared_Then_a_third_different_is_not_a_copy_and_tiny_ones_only_match_when_identical()
    {
        // Given: 7 of 10 words shared (about 54 % of all the words)
        const string a = "alpha beta gamma delta epsilon zeta eta theta iota kappa";
        const string b = "alpha beta gamma delta epsilon zeta eta lambda mu nu";

        // Then
        Assert.False(MessageKinds.NearDuplicate(a, b));
        Assert.True(MessageKinds.NearDuplicate(a, a.ToUpperInvariant() + "!"));
        Assert.True(MessageKinds.NearDuplicate("Thanks!", "thanks"));
        Assert.False(MessageKinds.NearDuplicate("ok ok", "ok"));
        Assert.False(MessageKinds.NearDuplicate("run it", "it run"));
        Assert.Equal(MessageKind.Ack, MessageKinds.Classify("Run it", "Run it")!.Kind);
        Assert.Equal(MessageKind.Request, MessageKinds.Classify("Run it", "Run it now please")!.Kind);
    }

    [Fact]
    public void Given_a_message_only_partly_like_the_previous_When_classified_Then_it_is_not_a_duplicate()
    {
        // Given: half the words are shared, which is not "nearly the same"
        var first = "Build clean, 4960 pass, view-anchor 43 PASS / 5 FAIL.";
        var half = "Build clean, 4960 pass, but the Windows lane is red now.";

        // Then
        Assert.False(MessageKinds.NearDuplicate(half, first));
        Assert.Equal(MessageKind.Result, MessageKinds.Classify(half, first)!.Kind);
        Assert.True(MessageKinds.NearDuplicate("Phase-a is merged and the release notes are updated", "Phase-a is merged and release notes are updated"));
    }

    [Fact]
    public void Given_a_long_repeat_When_classified_Then_it_is_still_an_Ack()
    {
        // Given
        var text = string.Join(' ', Enumerable.Repeat("the nightly job is queued behind the release build", 6));

        // Then
        Assert.Equal(MessageKind.Ack, MessageKinds.Classify(text, text)!.Kind);
    }

    [Theory]
    [InlineData("NO_REPLY")]
    [InlineData("  no_reply. ")]
    [InlineData("[SILENT]")]
    [InlineData("Message from 🤖 Ann (@ann): NO_REPLY")]
    [InlineData("")]
    [InlineData("   ")]
    public void Given_a_silent_turn_When_classified_Then_it_is_not_a_message(string text)
    {
        Assert.Null(MessageKinds.Classify(text));
    }

    [Theory]
    [InlineData("Message from 🤖 kHost (mac) (@khost-mac): Thanks!", "Thanks!")]
    [InlineData("[Via Studio group]\nRun it", "Run it")]
    [InlineData("[To all members of Studio]\nHello", "Hello")]
    [InlineData("[From Ann via Studio group] Stop this", "Stop this")]
    [InlineData("A [Via x] in the middle", "A [Via x] in the middle")]
    public void Given_a_stamp_or_prefix_When_made_plain_Then_only_the_words_remain(string text, string plain)
    {
        Assert.Equal(plain, MessageKinds.Plain(text));
    }

    [Fact]
    public void Given_the_stamp_is_long_When_classified_Then_it_does_not_count_toward_the_length()
    {
        // Given: stamp + prefix push the raw text past 200 characters, the words don't.
        var text = "Message from 🤖 " + new string('n', 150) + " (@x): [Via Studio group]\nThanks!";

        // Then
        Assert.Equal(MessageKind.Ack, MessageKinds.Classify(text)!.Kind);
    }

    [Fact]
    public void Given_every_kind_When_labelled_Then_the_chip_text_and_css_are_distinct()
    {
        var all = new[] { MessageKind.Request, MessageKind.Result, MessageKind.Blocker, MessageKind.Ack }.Select(k => new KindVerdict(k, "x")).ToList();
        Assert.Equal(["Request", "Result", "Blocker", "Ack"], all.Select(v => v.Label));
        Assert.Equal(["k-req", "k-res", "k-blk", "k-ack"], all.Select(v => v.Css));
    }
}

public class ChatterWatchTests
{
    private const string Req = "Run the smoke test on the Windows build.";
    private const string Res = "Smoke test is green, 12 of 12 pass.";

    private static readonly string[] Acks = ["Thanks!", "You're welcome", "Great, thanks", "Agreed", "Sounds good 👍", "Closing out"];

    // A bot-only thread: Ann (0) and Bo (1) trade the texts one a minute apart, alternating who sends.
    private static GroupThread Chat(params string[] texts) =>
        GroupThreads.Build([.. texts.Select((t, i) => ThreadFixtures.Letter(i * 60, i % 2, 1 - i % 2, t))]).Single();

    private static string[] AcksOf(int n) => [.. Enumerable.Range(0, n).Select(i => Acks[i % Acks.Length])];

    [Fact]
    public void Given_two_acks_after_a_request_When_watched_Then_it_is_chatter_but_not_a_loop()
    {
        // Given
        var thread = Chat([Req, .. AcksOf(2)]);

        // When
        var watch = ChatterWatch.Analyze(thread, null);

        // Then
        var run = Assert.Single(watch.Runs);
        Assert.Equal(2, run.Count);
        Assert.Equal(2, watch.Folded);
        Assert.False(watch.IsLoop);
        Assert.Equal(MessageKind.Request, watch.RootKind!.Kind);
        Assert.Equal(MessageKind.Ack, watch.Kinds[0].Kind);
    }

    [Fact]
    public void Given_one_ack_When_watched_Then_it_is_not_chatter()
    {
        var watch = ChatterWatch.Analyze(Chat(Req, Res, "Thanks"), null);
        Assert.Empty(watch.Runs);
        Assert.Equal(0, watch.Folded);
    }

    [Fact]
    public void Given_four_acks_in_a_row_When_watched_Then_it_is_a_loop_with_the_span_in_the_reason()
    {
        // Given: the acks come at minutes 1, 2, 3 and 4.
        var thread = Chat([Req, .. AcksOf(4)]);

        // When
        var watch = ChatterWatch.Analyze(thread, null);

        // Then
        Assert.True(watch.IsLoop);
        Assert.Equal("4 acks in 3 min", watch.LoopReason);
        Assert.Equal([0, 1], watch.LoopMembers.Order());
        Assert.False(watch.LoopByMax);
        Assert.Contains("4 acknowledgements", watch.Banner("Ann", "Bo"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(3, 3, true)]
    [InlineData(5, 4, false)]
    [InlineData(5, 5, true)]
    [InlineData(1, 2, true)]
    [InlineData(1, 1, false)]
    [InlineData(2, 2, true)]
    [InlineData(99, 19, false)]
    [InlineData(99, 20, true)]
    public void Given_a_setting_When_acks_run_Then_it_is_a_loop_from_that_many_in_a_row(int loopAfter, int acks, bool loop)
    {
        // Given: the setting is kept inside 2..20 (1 acts as 2, 99 as 20).
        var watch = ChatterWatch.Analyze(Chat([Req, .. AcksOf(acks)]), null, loopAfter);

        // Then
        Assert.Equal(loop, watch.IsLoop);
    }

    [Fact]
    public void Given_a_result_between_acks_When_watched_Then_the_run_resets_and_nothing_loops()
    {
        // Given: ack ack RESULT ack ack
        var thread = Chat([Req, "Thanks", "Agreed", Res, "Thanks", "Great, thanks"]);

        // When
        var watch = ChatterWatch.Analyze(thread, null);

        // Then
        Assert.Equal([2, 2], watch.Runs.Select(r => r.Count));
        Assert.False(watch.IsLoop);
        Assert.Equal(4, watch.Folded);
    }

    [Fact]
    public void Given_acks_between_different_pairs_When_watched_Then_they_are_not_one_run()
    {
        // Given: Ann→Bo ack, Bo→Cy ack, Cy→Bo ack
        var thread = GroupThreads.Build([ThreadFixtures.Letter(0, 0, 1, Req), ThreadFixtures.Letter(60, 1, 0, "Thanks"), ThreadFixtures.Letter(120, 1, 2, "Thanks"), ThreadFixtures.Letter(180, 2, 1, "You're welcome")]).Single();

        // When
        var watch = ChatterWatch.Analyze(thread, null);

        // Then: only the last two are the same pair
        var run = Assert.Single(watch.Runs);
        Assert.Equal(2, run.Count);
        Assert.Equal((1, 2), (run.A, run.B));
    }

    [Fact]
    public void Given_a_long_run_followed_by_a_result_When_watched_Then_it_is_chatter_but_no_longer_a_loop()
    {
        // Given
        var thread = Chat([Req, .. AcksOf(5), Res]);

        // When
        var watch = ChatterWatch.Analyze(thread, null);

        // Then
        Assert.Equal(5, Assert.Single(watch.Runs).Count);
        Assert.False(watch.IsLoop);
    }

    [Fact]
    public void Given_silent_turns_among_acks_When_watched_Then_they_neither_count_nor_break_the_run()
    {
        // Given
        var thread = Chat(Req, "Thanks", "NO_REPLY", "Agreed", "[SILENT]");

        // When
        var watch = ChatterWatch.Analyze(thread, 3);

        // Then
        Assert.Equal(3, watch.Exchanges);
        var run = Assert.Single(watch.Runs);
        Assert.Equal([0, 2], run.Children);
        Assert.False(watch.Kinds.ContainsKey(1));
        Assert.False(watch.IsLoop);
    }

    [Fact]
    public void Given_a_run_When_watched_Then_samples_are_plain_cut_and_name_who_said_them()
    {
        // Given
        var long_ = "Thanks a lot for the quick turnaround, really appreciate it, talk soon";
        var thread = Chat(Req, "Message from 🤖 Bo (@bo): Thanks!", long_);

        // When
        var run = Assert.Single(ChatterWatch.Analyze(thread, null).Runs);

        // Then
        Assert.Equal("Thanks!", run.Samples[0].Text);
        Assert.Equal(1, run.Samples[0].From);
        Assert.Equal(0, run.Samples[1].From);
        Assert.Equal(ChatterWatch.SampleChars, run.Samples[1].Text.Length);
        Assert.EndsWith("…", run.Samples[1].Text, StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromMinutes(1), run.Span);
    }

    [Fact]
    public void Given_a_run_answered_by_a_member_When_watched_Then_the_answer_means_the_thread_moved_on()
    {
        // Given: Ann is asked, Bo and Ann trade four acks, then Ann answers the person.
        var send = ThreadFixtures.Send("s1", 0, true, ThreadFixtures.Answered(0, 600, "All done."));
        var letters = new[] { ThreadFixtures.Letter(60, 0, 1, "Thanks"), ThreadFixtures.Letter(120, 1, 0, "Agreed"), ThreadFixtures.Letter(180, 0, 1, "Great, thanks"), ThreadFixtures.Letter(240, 1, 0, "Closing out") };
        var thread = GroupThreads.Build([send, .. letters]).Single();

        // When
        var watch = ChatterWatch.Analyze(thread, null);

        // Then
        Assert.Equal(4, Assert.Single(watch.Runs).Count);
        Assert.False(watch.IsLoop);
        Assert.Equal(4, watch.Exchanges);
    }

    [Fact]
    public void Given_more_messages_than_the_limit_and_no_new_work_in_the_last_half_When_watched_Then_it_is_a_loop()
    {
        // Given: 7 messages with a limit of 6; the last three are acks (the loop-after setting kept high so only the limit speaks).
        var thread = Chat([Req, Res, .. AcksOf(5)]);

        // When
        var watch = ChatterWatch.Analyze(thread, 6, 20);

        // Then
        Assert.True(watch.IsLoop);
        Assert.True(watch.LoopByMax);
        Assert.Equal("7 of 6 exchanges, no new work", watch.LoopReason);
        Assert.Equal(7, watch.Exchanges);
        Assert.Contains("past the group's limit of 6", watch.Banner("Ann", "Bo"), StringComparison.Ordinal);
    }

    [Fact]
    public void Given_more_messages_than_the_limit_but_a_recent_result_When_watched_Then_it_is_not_a_loop()
    {
        // Given: Request, Result, four acks, then a new Result inside the last half.
        var thread = Chat([Req, Res, .. AcksOf(4), "Windows: 5 FAIL, 43 pass"]);

        // When
        var watch = ChatterWatch.Analyze(thread, 6, 20);

        // Then
        Assert.False(watch.IsLoop);
        Assert.Equal(7, watch.Exchanges);
        Assert.Equal(MeterLevel.Over, watch.Meter);
    }

    [Theory]
    [InlineData(6, false)]
    [InlineData(7, true)]
    public void Given_exactly_the_limit_When_watched_Then_only_past_it_counts(int messages, bool loop)
    {
        // Given: first message a request, the rest acks, split between members who alternate so no pair differs.
        var thread = Chat([Req, .. AcksOf(messages - 1)]);

        // Then
        Assert.Equal(loop, ChatterWatch.Analyze(thread, 6, 20).IsLoop);
    }

    [Fact]
    public void Given_a_result_in_the_last_half_but_not_the_last_third_When_over_the_limit_Then_it_is_not_a_loop()
    {
        // Given: 7 messages, the Result is the 5th of them
        var thread = Chat(Req, "Thanks", "Agreed", "Great, thanks", Res, "Thanks!", "You're welcome");

        // Then
        Assert.False(ChatterWatch.Analyze(thread, 6, 20).IsLoop);
    }

    [Theory]
    [InlineData("3", 4, 3)]
    [InlineData(" 15 ", 4, 15)]
    [InlineData("0", 4, 2)]
    [InlineData("500", 4, 20)]
    [InlineData("lots", 7, 7)]
    [InlineData("", 5, 5)]
    public void Given_typed_text_When_parsed_Then_a_number_is_kept_inside_the_range_and_anything_else_keeps_the_old_value(string typed, int current, int expected)
    {
        Assert.Equal(expected, CollabDefaults.ParseLoopAfter(typed, current));
    }

    [Fact]
    public void Given_no_limit_When_many_messages_Then_the_limit_never_raises_a_loop_and_there_is_no_meter()
    {
        var watch = ChatterWatch.Analyze(Chat([Req, Res, .. AcksOf(3), Res, Res]), null, 20);
        Assert.False(watch.IsLoop);
        Assert.Null(watch.Meter);
        Assert.Equal(0, watch.Fill);
    }

    [Fact]
    public void Given_a_bot_only_thread_When_watched_Then_its_first_letter_counts_as_an_exchange_and_is_labelled()
    {
        var watch = ChatterWatch.Analyze(Chat("Merge order for phase-a?", "Phase-a first, then the 253 commits."), 6);
        Assert.Equal(2, watch.Exchanges);
        Assert.Equal(MessageKind.Request, watch.RootKind!.Kind);
        Assert.Equal(MessageKind.Result, watch.Kinds[0].Kind);
    }

    [Theory]
    [InlineData(1, 6, MeterLevel.Ok)]
    [InlineData(3, 6, MeterLevel.Ok)]
    [InlineData(4, 6, MeterLevel.Warn)]
    [InlineData(6, 6, MeterLevel.Warn)]
    [InlineData(7, 6, MeterLevel.Over)]
    [InlineData(2, 3, MeterLevel.Warn)]
    [InlineData(1, 3, MeterLevel.Ok)]
    public void Given_exchanges_and_a_limit_When_measured_Then_amber_from_two_thirds_and_red_past_it(int n, int max, MeterLevel level)
    {
        Assert.Equal(level, ChatterWatch.Level(n, max));
    }

    [Fact]
    public void Given_the_meter_When_filling_Then_it_is_n_over_max_and_stops_at_full()
    {
        var four = ChatterWatch.Analyze(Chat([Req, Res, "Thanks", "Agreed"]), 8);
        var nine = ChatterWatch.Analyze(Chat([Req, Res, .. AcksOf(7)]), 6, 20);
        Assert.Equal(0.5, four.Fill);
        Assert.Equal(1.0, nine.Fill);
    }
}

public class LoopActionTests
{
    private static GroupThread Looping(int from = 0, int to = 1) =>
        GroupThreads.Build([ThreadFixtures.Letter(0, from, to, "Run it"), .. new[] { "Thanks", "Agreed", "Great, thanks", "Closing out" }.Select((t, i) => ThreadFixtures.Letter(60 + i * 60, i % 2 == 0 ? to : from, i % 2 == 0 ? from : to, t))]).Single();

    [Fact]
    public void Given_a_loop_between_two_members_When_asked_to_stop_Then_exactly_those_two_get_the_marked_stop_text()
    {
        // Given: Bo (1) and Cy (2) loop; Ann (0) started it.
        var thread = GroupThreads.Build([ThreadFixtures.Letter(0, 0, 1, "Run it"), ThreadFixtures.Letter(60, 1, 2, "Thanks"), ThreadFixtures.Letter(120, 2, 1, "Agreed"), ThreadFixtures.Letter(180, 1, 2, "Great, thanks"), ThreadFixtures.Letter(240, 2, 1, "Closing out")]).Single();
        var watch = ChatterWatch.Analyze(thread, null);

        // When
        var plan = LoopStop.Plan("Studio", watch, mark: true);

        // Then
        Assert.Equal([1, 2], plan.Select(p => p.Member).Order());
        Assert.All(plan, p => Assert.Equal("[Via Studio group]\nStop this exchange: it has no new work. End your turn with NO_REPLY; don't reply to this.", p.Text));
    }

    [Fact]
    public void Given_the_marker_is_off_When_asked_to_stop_Then_the_text_goes_without_the_via_line()
    {
        var plan = LoopStop.Plan("Studio", ChatterWatch.Analyze(Looping(), null), mark: false);
        Assert.Equal(2, plan.Count);
        Assert.All(plan, p => Assert.Equal(LoopStop.Body, p.Text));
    }

    [Fact]
    public void Given_a_thread_that_does_not_loop_When_asked_to_stop_Then_nothing_is_planned()
    {
        var calm = GroupThreads.Build([ThreadFixtures.Letter(0, 0, 1, "Run it"), ThreadFixtures.Letter(60, 1, 0, "Thanks")]).Single();
        Assert.Empty(LoopStop.Plan("Studio", ChatterWatch.Analyze(calm, null), true));
    }

    [Fact]
    public void Given_a_loop_When_the_person_says_not_a_loop_Then_that_thread_stops_alerting_but_others_and_other_groups_still_do()
    {
        // Given
        var alerts = new LoopAlerts();
        var a = Looping();
        var b = GroupThreads.Build([ThreadFixtures.Letter(10_000, 0, 2, "Run it"), .. new[] { "Thanks", "Agreed", "Great, thanks", "Closing out" }.Select((t, i) => ThreadFixtures.Letter(10_060 + i * 60, i % 2 == 0 ? 2 : 0, i % 2 == 0 ? 0 : 2, t))]).Last();
        IReadOnlyList<GroupThread> both = [a, b];
        Assert.Equal(2, alerts.Looping("studio", both, null, 4).Count);

        // When
        alerts.Dismiss("studio", a.Id);

        // Then
        Assert.Equal([b.Id], alerts.Looping("studio", both, null, 4).Select(p => p.Thread.Id));
        Assert.Equal(2, alerts.Looping("other", both, null, 4).Count);
        Assert.True(alerts.IsDismissed("studio", a.Id));
        Assert.False(alerts.IsDismissed("studio", b.Id));
    }

    [Fact]
    public void Given_chatter_only_When_counting_loops_Then_nothing_is_raised()
    {
        var chatter = GroupThreads.Build([ThreadFixtures.Letter(0, 0, 1, "Run it"), ThreadFixtures.Letter(60, 1, 0, "Thanks"), ThreadFixtures.Letter(120, 0, 1, "Agreed")]).Single();
        Assert.Empty(new LoopAlerts().Looping("studio", [chatter], 6, 4));
    }
}

public class ChatterSettingsTests
{
    [Fact]
    public void Given_the_defaults_When_read_Then_folding_is_on_and_a_loop_is_four_acks()
    {
        var d = new CollabDefaults();
        Assert.True(d.FoldAcks);
        Assert.Equal(4, d.LoopAfter);
        Assert.Equal(4, d.LoopAfterCount);
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 2)]
    [InlineData(2, 2)]
    [InlineData(7, 7)]
    [InlineData(20, 20)]
    [InlineData(99, 20)]
    public void Given_a_saved_number_When_read_Then_it_is_kept_inside_two_to_twenty(int saved, int used)
    {
        Assert.Equal(used, new CollabDefaults { LoopAfter = saved }.LoopAfterCount);
    }

    [Fact]
    public void Given_an_old_layout_without_the_keys_When_loaded_Then_the_defaults_stand_and_saved_values_come_back()
    {
        // Given: a layout from before the settings existed
        var path = Path.Combine(Directory.CreateTempSubdirectory().FullName, "layout.json");
        File.WriteAllText(path, "{\"Collab\":{\"MarkBroadcast\":false}}");

        // When
        var old = new ShellLayoutStore(path);

        // Then
        Assert.True(old.Layout.Collab.FoldAcks);
        Assert.Equal(4, old.Layout.Collab.LoopAfter);
        Assert.False(old.Layout.Collab.MarkBroadcast);

        // When
        old.Update(l => l with { Collab = l.Collab with { FoldAcks = false, LoopAfter = 9 } });
        var again = new ShellLayoutStore(path).Layout.Collab;

        // Then
        Assert.False(again.FoldAcks);
        Assert.Equal(9, again.LoopAfter);
    }

    [Fact]
    public void Given_the_catalog_When_listing_Collab_Groups_Then_both_rows_are_there_with_their_wording()
    {
        Assert.Equal("Fold acknowledgements in the Conversation", SettingsCatalog.Label("collab-fold-acks"));
        Assert.Equal("Call it a loop after N acknowledgements in a row", SettingsCatalog.Label("collab-loop-after"));
    }
}
