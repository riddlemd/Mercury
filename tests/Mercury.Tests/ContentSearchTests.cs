using Mercury.Core.CommandCenter;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class ContentSearchTests
{
    private static readonly DateTimeOffset T = DateTimeOffset.UnixEpoch.AddDays(20000);

    private static SearchHit Hit(string gateway, string id, int minutesAgo, string title = "t") =>
        new(gateway, "default", id, title, $">>>{id}<<<", null, null, T.AddMinutes(-minutesAgo), false);

    private sealed class Machine(string id, bool online = true) : ISearchMachine
    {
        public string Id { get; } = id;
        public string Label { get; } = id.ToUpperInvariant();
        public bool Online { get; set; } = online;
        public string? OfflineReason { get; set; } = "asleep";
        public readonly List<string> Asked = [];
        public readonly List<CancellationToken> Tokens = [];
        public Func<string, CancellationToken, Task<IReadOnlyList<SearchHit>>> Answer = (_, _) => Task.FromResult<IReadOnlyList<SearchHit>>([]);

        public Task<IReadOnlyList<SearchHit>> SearchAsync(string query, CancellationToken ct)
        {
            lock (Asked) { Asked.Add(query); Tokens.Add(ct); }
            return Answer(query, ct);
        }
    }

    /// <summary>The typing pause, held open until the test releases it, so "after 200 ms" is exact rather than slept.</summary>
    private sealed class Pause
    {
        private readonly List<TaskCompletionSource> _waiting = [];
        public int Count { get { lock (_waiting) return _waiting.Count; } }

        public Task Delay(TimeSpan span, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ct.Register(() => tcs.TrySetCanceled(ct));
            lock (_waiting) _waiting.Add(tcs);
            return tcs.Task;
        }

        public void ReleaseAll() { lock (_waiting) foreach (var w in _waiting) w.TrySetResult(); }
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 300 && !done(); i++) await Task.Delay(10);
        Assert.True(done(), "timed out waiting");
    }

    [Fact]
    public async Task Given_a_query_When_the_typing_pause_has_not_ended_Then_no_machine_is_asked_and_after_it_every_online_machine_is()
    {
        // Given
        var (a, b) = (new Machine("a"), new Machine("b"));
        var pause = new Pause();
        var search = new ContentSearch(() => [a, b], delay: pause.Delay);

        // When
        search.Query("flight");

        // Then
        Assert.True(search.State.Pending);
        Assert.Empty(a.Asked);
        pause.ReleaseAll();
        await Until(() => !search.State.Pending);
        Assert.Equal(["flight"], a.Asked);
        Assert.Equal(["flight"], b.Asked);
    }

    [Fact]
    public async Task Given_a_query_still_waiting_out_its_pause_When_the_next_letter_is_typed_Then_the_first_is_cancelled_and_only_the_second_is_ever_asked()
    {
        // Given
        var a = new Machine("a");
        var pause = new Pause();
        var search = new ContentSearch(() => [a], delay: pause.Delay);
        search.Query("fli");

        // When
        search.Query("flig");
        pause.ReleaseAll();
        await Until(() => !search.State.Pending && search.State.Machines.Count == 1);

        // Then
        Assert.Equal(["flig"], a.Asked);
        Assert.Equal("flig", search.State.Query);
    }

    [Fact]
    public async Task Given_two_machines_with_hits_When_both_answer_Then_the_hits_merge_newest_first_with_one_row_per_chat()
    {
        // Given
        var a = new Machine("a") { Answer = (_, _) => Task.FromResult<IReadOnlyList<SearchHit>>([Hit("a", "x", 30), Hit("a", "dup", 10)]) };
        var b = new Machine("b") { Answer = (_, _) => Task.FromResult<IReadOnlyList<SearchHit>>([Hit("b", "y", 5), Hit("a", "dup", 20)]) };
        var search = new ContentSearch(() => [a, b], delay: (_, _) => Task.CompletedTask);

        // When
        search.Query("flight");
        await Until(() => !search.State.Pending);

        // Then
        Assert.Equal(["y", "dup", "x"], search.State.Hits.Select(h => h.SessionId));
        Assert.Equal(10, (T - search.State.Hits[1].LastActive).TotalMinutes);
    }

    [Fact]
    public async Task Given_an_offline_machine_When_searching_Then_it_is_never_asked_and_marked_offline_while_the_others_answer()
    {
        // Given
        var online = new Machine("a") { Answer = (_, _) => Task.FromResult<IReadOnlyList<SearchHit>>([Hit("a", "x", 1)]) };
        var offline = new Machine("b", online: false);
        var search = new ContentSearch(() => [online, offline], delay: (_, _) => Task.CompletedTask);

        // When
        search.Query("flight");
        await Until(() => !search.State.Pending);

        // Then
        Assert.Empty(offline.Asked);
        var status = search.State.Machines.Single(m => m.Id == "b");
        Assert.Equal(SearchStatus.Offline, status.Status);
        Assert.Equal("asleep", status.Message);
        Assert.Equal(["x"], search.State.Hits.Select(h => h.SessionId));
    }

    [Fact]
    public async Task Given_a_machine_that_never_answers_When_the_other_has_hits_Then_those_show_at_once_and_the_slow_one_times_out_without_blocking()
    {
        // Given
        var fast = new Machine("a") { Answer = (_, _) => Task.FromResult<IReadOnlyList<SearchHit>>([Hit("a", "x", 1)]) };
        var slow = new Machine("b") { Answer = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return []; } };
        var search = new ContentSearch(() => [fast, slow], machineTimeout: TimeSpan.FromMilliseconds(150), delay: (_, _) => Task.CompletedTask);

        // When
        search.Query("flight");
        await Until(() => search.State.Hits.Count == 1);

        // Then: the fast machine's hit is up while the slow one is still pending
        Assert.True(search.State.Pending);
        Assert.Equal(SearchStatus.Searching, search.State.Machines.Single(m => m.Id == "b").Status);
        await Until(() => !search.State.Pending);
        Assert.Equal(SearchStatus.TimedOut, search.State.Machines.Single(m => m.Id == "b").Status);
        Assert.Equal(["x"], search.State.Hits.Select(h => h.SessionId));
    }

    [Fact]
    public async Task Given_a_slow_search_in_flight_When_a_newer_query_starts_Then_the_old_one_is_cancelled_and_its_late_answer_never_shows()
    {
        // Given
        var release = new TaskCompletionSource();
        var a = new Machine("a")
        {
            Answer = async (query, ct) =>
            {
                if (query == "old") { await release.Task; return [Hit("a", "stale", 1)]; }
                return [Hit("a", "fresh", 1)];
            },
        };
        var search = new ContentSearch(() => [a], delay: (_, _) => Task.CompletedTask);
        search.Query("old");
        await Until(() => a.Asked.Contains("old"));

        // When
        search.Query("new");
        await Until(() => !search.State.Pending);
        release.SetResult();
        await Task.Delay(100);

        // Then
        Assert.True(a.Tokens[0].IsCancellationRequested);
        Assert.Equal("new", search.State.Query);
        Assert.Equal(["fresh"], search.State.Hits.Select(h => h.SessionId));
    }

    [Fact]
    public async Task Given_one_machine_that_errors_When_the_other_answers_Then_the_error_is_reported_for_that_machine_only()
    {
        // Given
        var broken = new Machine("a") { Answer = (_, _) => throw new HttpRequestException("502 bad gateway") };
        var fine = new Machine("b") { Answer = (_, _) => Task.FromResult<IReadOnlyList<SearchHit>>([Hit("b", "y", 1)]) };
        var search = new ContentSearch(() => [broken, fine], delay: (_, _) => Task.CompletedTask);

        // When
        search.Query("flight");
        await Until(() => !search.State.Pending);

        // Then
        var status = search.State.Machines.Single(m => m.Id == "a");
        Assert.Equal(SearchStatus.Failed, status.Status);
        Assert.Contains("502", status.Message);
        Assert.Equal(["y"], search.State.Hits.Select(h => h.SessionId));
    }

    [Fact]
    public async Task Given_results_on_screen_When_the_query_is_cleared_or_one_letter_Then_hits_go_and_nothing_is_asked()
    {
        // Given
        var a = new Machine("a") { Answer = (_, _) => Task.FromResult<IReadOnlyList<SearchHit>>([Hit("a", "x", 1)]) };
        var search = new ContentSearch(() => [a], delay: (_, _) => Task.CompletedTask);
        search.Query("flight");
        await Until(() => !search.State.Pending);

        // When
        search.Query("f");

        // Then
        Assert.Empty(search.State.Hits);
        Assert.False(search.State.Pending);
        Assert.Single(a.Asked);
    }

    [Fact]
    public async Task Given_no_machines_registered_When_searching_Then_it_finishes_with_no_hits()
    {
        // Given
        var search = new ContentSearch(() => [], delay: (_, _) => Task.CompletedTask);

        // When
        search.Query("flight");
        await Until(() => !search.State.Pending);

        // Then
        Assert.Empty(search.State.Hits);
    }

    [Fact]
    public void Given_some_agents_failed_on_a_machine_When_combining_Then_the_others_hits_stand_and_only_all_failing_raises()
    {
        // Given
        var hit = Hit("a", "x", 1);
        IReadOnlyList<SearchHit> none = [];
        var boom = new HttpRequestException("boom");

        // When
        var partial = GatewaySearchMachine.Combine([([hit], null), (none, boom)]);
        var allFailed = Assert.Throws<HttpRequestException>(() => GatewaySearchMachine.Combine([(none, boom), (none, boom)]));
        var noAgents = GatewaySearchMachine.Combine([]);

        // Then
        Assert.Equal([hit], partial);
        Assert.Equal("boom", allFailed.Message);
        Assert.Empty(noAgents);
    }
}
