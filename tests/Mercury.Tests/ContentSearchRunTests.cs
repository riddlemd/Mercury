using Mercury.Core.CommandCenter;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class ContentSearchRunTests
{
    private sealed class Machine(string id) : ISearchMachine
    {
        public string Id { get; } = id;
        public string Label { get; } = id.ToUpperInvariant();
        public bool Online => true;
        public string? OfflineReason => null;
        public Task<IReadOnlyList<SearchHit>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<SearchHit>>([]);
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 300 && !done(); i++) await Task.Delay(10);
        Assert.True(done(), "timed out waiting");
    }

    private static bool Disposed(CancellationToken token)
    {
        try { _ = token.WaitHandle; return false; }
        catch (ObjectDisposedException) { return true; }
    }

    [Fact]
    public async Task Given_the_machine_list_throws_When_a_query_runs_Then_the_search_stops_pending_instead_of_hanging()
    {
        // Given
        var search = new ContentSearch(() => throw new InvalidOperationException("roster broke"), delay: (_, _) => Task.CompletedTask);

        // When
        search.Query("needle");
        await Task.Delay(100);

        // Then
        Assert.False(search.State.Pending);
        Assert.Empty(search.State.Hits);
    }

    [Fact]
    public async Task Given_a_machine_whose_name_throws_When_a_query_runs_Then_the_machines_already_listed_fail_and_the_search_ends()
    {
        // Given
        var search = new ContentSearch(() => [new Machine("a"), new BrokenLabel()], delay: (_, _) => Task.CompletedTask);

        // When
        search.Query("needle");
        await Until(() => !search.State.Pending);

        // Then
        var listed = Assert.Single(search.State.Machines);
        Assert.Equal((SearchStatus.Failed, "no label"), (listed.Status, listed.Message));
    }

    private sealed class BrokenLabel : ISearchMachine
    {
        public string Id => "x";
        public string Label => throw new InvalidOperationException("no label");
        public bool Online => true;
        public string? OfflineReason => null;
        public Task<IReadOnlyList<SearchHit>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<SearchHit>>([]);
    }

    [Fact]
    public async Task Given_a_failing_run_that_a_newer_query_replaced_When_it_reports_Then_the_newer_query_keeps_its_state()
    {
        // Given
        var calls = 0;
        ContentSearch? search = null;
        search = new ContentSearch(
            () =>
            {
                if (++calls == 1) { search!.Query("second"); throw new InvalidOperationException("boom"); }
                return [];
            },
            delay: (_, ct) => calls == 0 ? Task.CompletedTask : Task.Delay(Timeout.Infinite, ct));

        // When
        search.Query("first");
        await Until(() => calls == 1);
        await Task.Delay(100);

        // Then
        Assert.Equal(("second", true), (search.State.Query, search.State.Pending));
        search.Clear();
    }

    [Fact]
    public async Task Given_a_finished_search_When_it_is_done_Then_its_cancellation_source_is_disposed()
    {
        // Given
        CancellationToken seen = default;
        var search = new ContentSearch(() => [new Machine("a")], delay: (_, ct) => { seen = ct; return Task.CompletedTask; });

        // When
        search.Query("needle");
        await Until(() => !search.State.Pending);

        // Then
        await Until(() => Disposed(seen));
    }

    [Fact]
    public async Task Given_a_query_replaced_by_a_newer_one_When_the_old_one_ends_Then_its_cancellation_source_is_disposed()
    {
        // Given
        var tokens = new List<CancellationToken>();
        var search = new ContentSearch(() => [], delay: async (_, ct) =>
            {
                lock (tokens) tokens.Add(ct);
                // The old run ends well after the newer one has started, as a real search's cleanup does.
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { await Task.Delay(100); throw; }
            });
        search.Query("first");
        await Until(() => { lock (tokens) return tokens.Count == 1; });

        // When
        search.Query("second");
        await Until(() => { lock (tokens) return tokens.Count == 2; });
        await Until(() => Disposed(tokens[0]));
        search.Query("third");

        // Then
        await Until(() => Disposed(tokens[0]) && Disposed(tokens[1]));
        search.Clear();
    }

    [Fact]
    public async Task Given_a_search_that_finished_When_a_new_query_comes_Then_it_runs_without_touching_the_old_source()
    {
        // Given
        var search = new ContentSearch(() => [new Machine("a")], delay: (_, _) => Task.CompletedTask);
        search.Query("first");
        await Until(() => !search.State.Pending);
        await Task.Delay(50);

        // When
        var error = Record.Exception(() => search.Query("second"));
        await Until(() => !search.State.Pending);

        // Then
        Assert.Null(error);
        Assert.Equal("second", search.State.Query);
    }
}
