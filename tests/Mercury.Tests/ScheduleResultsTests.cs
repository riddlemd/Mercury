using System.Text.Json.Nodes;
using Mercury.Core.Agents;
using Mercury.Core.Gateway;
using Mercury.Core.Schedules;
using Mercury.Core.Sessions;

namespace Mercury.Tests;

public class ScheduleResultsTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private static JsonObject Item(string id, double at, bool unread = true, bool running = false, bool? failed = null, string name = "Digest", string preview = "All good")
    {
        var o = new JsonObject
        {
            ["session_id"] = id, ["job_id"] = "job-" + id, ["job_name"] = name, ["delivered_at"] = at,
            ["preview"] = preview, ["unread"] = unread, ["running"] = running,
        };
        if (failed is { } f) o["failed"] = f;
        return o;
    }

    // Cloned: a test's answer hands out the same items to every listing, and a JSON node has one parent.
    private static JsonObject Listing(params JsonObject[] items) =>
        new() { ["items"] = new JsonArray([.. items.Select(i => i.DeepClone())]), ["unread_count"] = items.Count(i => i["unread"]!.GetValue<bool>()), ["archive"] = true };

    private static ScheduleResult Result(string id, int minutes, bool unread = true, bool running = false, bool failed = false, string name = "Digest", string preview = "All good") =>
        new(id, "job-" + id, name, T0.AddMinutes(minutes), preview, unread, running, failed);

    // ---- the client ----

    [Fact]
    public async Task Given_an_inbox_list_answer_When_listed_Then_items_come_newest_first_with_their_marks_and_the_gateway_count()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["inbox.list"] = _ => new JsonObject
        {
            ["items"] = new JsonArray(Item("old", 1_800_000_000, unread: false), Item("new", 1_800_000_600, failed: true, preview: "Timed out")),
            ["unread_count"] = 7,
        };

        // When
        var page = await new ScheduleResultsClient(rpc).ListAsync("coder");

        // Then
        Assert.NotNull(page);
        Assert.Equal(["new:True:True:Timed out", "old:False:False:All good"], page.Items.Select(i => $"{i.SessionId}:{i.Unread}:{i.Failed}:{i.Preview}"));
        Assert.Equal(T0.AddMinutes(10), page.Items[0].DeliveredAt);
        Assert.Equal(7, page.UnreadCount);
    }

    [Fact]
    public async Task Given_an_agent_other_than_the_launch_profile_When_listed_Then_the_call_names_it_and_asks_for_the_whole_window()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["inbox.list"] = _ => Listing();
        var client = new ScheduleResultsClient(rpc);

        // When
        await client.ListAsync("coder");
        var coder = rpc.Last("inbox.list");
        await client.ListAsync(SessionActions.LaunchProfile);
        var launch = rpc.Last("inbox.list");

        // Then
        Assert.Equal("coder", coder["profile"]?.GetValue<string>());
        Assert.Equal(ScheduleResultsClient.ListLimit, coder["limit"]?.GetValue<int>());
        Assert.Null(launch["profile"]);
    }

    [Fact]
    public async Task Given_a_gateway_without_the_inbox_When_listed_Then_it_reads_as_no_inbox_not_an_error()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Failures["inbox.list"] = new GatewayRpcException("inbox.list", -32601, "unknown_method");

        // When
        var page = await new ScheduleResultsClient(rpc).ListAsync("default");

        // Then
        Assert.Null(page);
    }

    [Fact]
    public void Given_an_older_gateway_When_an_item_has_no_failed_field_Then_it_is_not_failed()
    {
        // When
        var result = ScheduleResult.Parse(Item("a", 1_800_000_000));

        // Then
        Assert.NotNull(result);
        Assert.False(result.Failed);
    }

    [Fact]
    public async Task Given_a_result_When_marked_read_Then_inbox_read_carries_the_session_and_the_answer_decides()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["inbox.read"] = p => new JsonObject { ["session_id"] = p["session_id"]!.GetValue<string>(), ["unread"] = false };

        // When
        var unread = await new ScheduleResultsClient(rpc).MarkAsync("coder", "run-1", read: true);

        // Then
        Assert.False(unread);
        var sent = rpc.Last("inbox.read");
        Assert.Equal(["run-1", "True", "coder"], [sent["session_id"]!.GetValue<string>(), sent["read"]!.GetValue<bool>().ToString(), sent["profile"]!.GetValue<string>()]);
    }

    // ---- the watch ----

    [Fact]
    public void Given_results_already_there_When_the_agent_is_first_listed_Then_nothing_is_news()
    {
        // Given
        var watch = new ScheduleResultsWatch();

        // When
        var fresh = watch.Update("local/coder", [Result("a", 0), Result("b", 5)]);

        // Then
        Assert.Empty(fresh);
    }

    [Fact]
    public void Given_a_baseline_When_a_new_unread_run_arrives_Then_it_is_news_once()
    {
        // Given
        var watch = new ScheduleResultsWatch();
        watch.Update("local/coder", [Result("a", 0)]);

        // When
        var first = watch.Update("local/coder", [Result("b", 10), Result("a", 0)]);
        var again = watch.Update("local/coder", [Result("b", 10), Result("a", 0)]);

        // Then
        Assert.Equal(["b"], first.Select(r => r.SessionId));
        Assert.Empty(again);
    }

    [Fact]
    public void Given_a_run_first_seen_running_When_it_finishes_Then_it_is_news_then()
    {
        // Given
        var watch = new ScheduleResultsWatch();
        watch.Update("local/coder", [Result("a", 0, running: true)]);

        // When
        var whileRunning = watch.Update("local/coder", [Result("a", 0, running: true)]);
        var finished = watch.Update("local/coder", [Result("a", 0)]);

        // Then
        Assert.Empty(whileRunning);
        Assert.Equal(["a"], finished.Select(r => r.SessionId));
    }

    [Fact]
    public void Given_a_baseline_When_a_new_run_arrives_already_read_Then_it_needs_nobody()
    {
        // Given
        var watch = new ScheduleResultsWatch();
        watch.Update("local/coder", [Result("a", 0)]);

        // When
        var fresh = watch.Update("local/coder", [Result("b", 10, unread: false), Result("a", 0)]);

        // Then
        Assert.Empty(fresh);
    }

    [Fact]
    public void Given_a_baseline_When_an_older_run_scrolls_into_the_window_Then_it_is_not_news()
    {
        // Given
        var watch = new ScheduleResultsWatch();
        watch.Update("local/coder", [Result("b", 10)]);

        // When
        var fresh = watch.Update("local/coder", [Result("b", 10), Result("old", 0)]);

        // Then
        Assert.Empty(fresh);
    }

    [Fact]
    public void Given_two_agents_When_one_is_listed_first_Then_each_has_its_own_baseline()
    {
        // Given
        var watch = new ScheduleResultsWatch();
        watch.Update("local/coder", [Result("a", 0)]);

        // When
        var other = watch.Update("local/writer", [Result("w", 20)]);

        // Then
        Assert.Empty(other);
    }

    // ---- the book ----

    [Fact]
    public async Task Given_a_machine_without_the_inbox_When_refreshed_Then_its_results_are_hidden_until_reconsidered()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["inbox.list"] = _ => Listing(Item("a", 1_800_000_000));
        var book = new ScheduleResultsBook();
        var client = new ScheduleResultsClient(rpc);
        await book.RefreshAsync("remote", "coder", client);
        rpc.Failures["inbox.list"] = new GatewayRpcException("inbox.list", -32601, "unknown_method");

        // When
        var fresh = await book.RefreshAsync("remote", "coder", client);
        var hidden = (book.Page("remote", "coder"), book.IsUnsupported("remote"));
        book.Reconsider("remote");

        // Then
        Assert.Empty(fresh);
        Assert.Equal((null, true), hidden);
        Assert.False(book.IsUnsupported("remote"));
    }

    [Fact]
    public async Task Given_a_listed_agent_When_a_run_finishes_Then_refresh_returns_it_and_the_page_counts_it()
    {
        // Given
        var rpc = new FakeRpc();
        var items = new[] { Item("a", 1_800_000_000, unread: false) };
        rpc.Answers["inbox.list"] = _ => Listing(items);
        var book = new ScheduleResultsBook();
        var client = new ScheduleResultsClient(rpc);
        var changes = 0;
        book.Changed += () => changes++;
        await book.RefreshAsync("local", "coder", client);

        // When
        items = [Item("b", 1_800_000_600), Item("a", 1_800_000_000, unread: false)];
        var fresh = await book.RefreshAsync("local", "coder", client);

        // Then
        Assert.Equal(["b"], fresh.Select(r => r.SessionId));
        Assert.Equal(1, book.Page("local", "coder")!.UnreadCount);
        Assert.Equal(1, book.UnreadCount());
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task Given_an_unread_result_When_marked_read_Then_it_shows_read_at_once_and_stays_read()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["inbox.list"] = _ => Listing(Item("a", 1_800_000_000));
        rpc.Answers["inbox.read"] = _ => new JsonObject { ["session_id"] = "a", ["unread"] = false };
        var gate = rpc.Gates["inbox.read"] = new TaskCompletionSource();
        var book = new ScheduleResultsBook();
        var client = new ScheduleResultsClient(rpc);
        await book.RefreshAsync("local", "coder", client);

        // When
        var mark = book.MarkAsync("local", "coder", "a", read: true, client);
        var during = book.Page("local", "coder")!;
        // A listing that lands mid-write still says unread; it must not repaint the old state.
        await book.RefreshAsync("local", "coder", client);
        var afterListing = book.Page("local", "coder")!;
        gate.SetResult();
        await mark;

        // Then
        Assert.Equal((false, 0), (during.Items[0].Unread, during.UnreadCount));
        Assert.Equal((false, 0), (afterListing.Items[0].Unread, afterListing.UnreadCount));
        Assert.False(book.Page("local", "coder")!.Items[0].Unread);
    }

    [Fact]
    public async Task Given_a_gateway_that_refuses_the_mark_When_marked_read_Then_the_result_goes_back_to_unread_and_the_refusal_is_raised()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["inbox.list"] = _ => Listing(Item("a", 1_800_000_000));
        rpc.Failures["inbox.read"] = new GatewayRpcException("inbox.read", 4003, "permission_denied");
        var book = new ScheduleResultsBook();
        var client = new ScheduleResultsClient(rpc);
        await book.RefreshAsync("local", "coder", client);

        // When
        var error = await Assert.ThrowsAsync<GatewayRpcException>(() => book.MarkAsync("local", "coder", "a", read: true, client));

        // Then
        Assert.Equal("permission_denied", error.Reason);
        Assert.Equal((true, 1), (book.Page("local", "coder")!.Items[0].Unread, book.Page("local", "coder")!.UnreadCount));
    }

    [Fact]
    public async Task Given_an_agent_gone_from_the_roster_When_kept_Then_its_results_go()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["inbox.list"] = _ => Listing(Item("a", 1_800_000_000));
        var book = new ScheduleResultsBook();
        var client = new ScheduleResultsClient(rpc);
        await book.RefreshAsync("local", "coder", client);
        await book.RefreshAsync("local", "writer", client);

        // When
        book.Keep("local", ["writer"]);

        // Then
        Assert.Null(book.Page("local", "coder"));
        Assert.NotNull(book.Page("local", "writer"));
    }

    [Fact]
    public async Task Given_machines_in_each_state_When_asked_Then_an_empty_inbox_reads_apart_from_a_missing_one()
    {
        // Given
        var empty = new FakeRpc();
        empty.Answers["inbox.list"] = _ => Listing();
        var missing = new FakeRpc();
        missing.Failures["inbox.list"] = new GatewayRpcException("inbox.list", -32601, "unknown_method");
        var book = new ScheduleResultsBook();

        // When
        await book.RefreshAsync("local", "coder", new ScheduleResultsClient(empty));
        await book.RefreshAsync("serve", "coder", new ScheduleResultsClient(missing));

        // Then
        Assert.Equal(["listed", "none", "unknown"], [book.StateOf("local"), book.StateOf("serve"), book.StateOf("other")]);
    }

    // ---- the page and the notice ----

    [Fact]
    public void Given_an_agent_whose_one_shot_job_is_gone_When_grouped_with_its_results_Then_it_still_has_a_group()
    {
        // Given
        var roster = new[] { new ProfileInfo("default", "", "Hermes", "", true, false), new ProfileInfo("coder", "", "Coder", "", false, false) };
        var jobs = new Dictionary<string, IReadOnlyList<RoutineRow>> { ["coder"] = [] };

        // When
        var groups = ScheduleGroups.Build(roster, jobs, new HashSet<string> { "coder" });

        // Then
        Assert.Equal(["coder"], groups.Select(g => g.Agent.Name));
        Assert.Empty(groups[0].Jobs);
    }

    [Theory]
    [InlineData(false, "All good", "Digest: All good")]
    [InlineData(false, "", "Digest finished.")]
    [InlineData(true, "Timed out", "Digest failed: Timed out")]
    [InlineData(true, "", "Digest failed.")]
    public void Given_one_new_result_When_worded_for_a_notice_Then_it_names_the_job_and_how_it_ended(bool failed, string preview, string expected)
    {
        // When
        var text = ScheduleResultWording.NoticeText([Result("a", 0, failed: failed, preview: preview)]);

        // Then
        Assert.Equal(expected, text);
    }

    [Fact]
    public void Given_several_new_results_When_worded_for_a_notice_Then_it_counts_them_and_the_failures()
    {
        // When
        var text = ScheduleResultWording.NoticeText([Result("a", 0, name: "Digest"), Result("b", 1, failed: true, name: "Backup"), Result("c", 2, name: "Digest")]);

        // Then
        Assert.Equal("3 new results (1 failed): Digest, Backup", text);
    }

    [Fact]
    public void Given_a_job_without_a_name_When_shown_Then_a_plain_name_stands_in()
    {
        // When / Then
        Assert.Equal("Scheduled run", Result("a", 0, name: "  ").DisplayName);
    }
}
