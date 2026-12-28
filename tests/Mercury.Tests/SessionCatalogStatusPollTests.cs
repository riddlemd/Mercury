using Mercury.Core.Sessions;

namespace Mercury.Tests;

public class SessionCatalogStatusPollTests
{
    private sealed class PollSource : ISessionSource
    {
        public Func<CancellationToken, Task<IReadOnlyDictionary<string, SessionStatus>>> Active { get; set; } =
            _ => Task.FromResult<IReadOnlyDictionary<string, SessionStatus>>(new Dictionary<string, SessionStatus>());

        private static readonly ProfileInfo Profile = new("default", "/h/default", "default", "red", true, false);

        public Task<IReadOnlyList<ProfileInfo>> ListProfilesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProfileInfo>>([Profile]);

        public Task<SidebarPage> ListSessionsAsync(ProfileInfo profile, int limit, string? etag, CancellationToken ct) =>
            Task.FromResult(new SidebarPage([FakeSessionSource.Row("default", "a")], "t", false, false, 1));

        public Task<IReadOnlyDictionary<string, SessionStatus>> ActiveAsync(ProfileInfo profile, CancellationToken ct) => Active(ct);
    }

    [Fact]
    public async Task Given_the_status_call_times_out_When_the_status_is_polled_Then_the_poll_does_not_throw()
    {
        // Given
        var source = new PollSource();
        await using var catalog = new SessionCatalog(source, TimeSpan.FromMilliseconds(20));
        await catalog.LoadAsync();
        await catalog.WhenIdleAsync();
        source.Active = _ => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 300 seconds elapsing.");

        // When
        var error = await Record.ExceptionAsync(() => catalog.RefreshStatusAsync());

        // Then
        Assert.Null(error);
    }

    [Fact]
    public async Task Given_a_poll_that_timed_out_When_the_next_poll_answers_Then_the_status_updates()
    {
        // Given
        var source = new PollSource();
        await using var catalog = new SessionCatalog(source, TimeSpan.FromMilliseconds(20));
        await catalog.LoadAsync();
        await catalog.WhenIdleAsync();
        source.Active = _ => throw new TaskCanceledException("timeout");
        await catalog.RefreshStatusAsync();
        source.Active = _ => Task.FromResult<IReadOnlyDictionary<string, SessionStatus>>(new Dictionary<string, SessionStatus> { ["a"] = SessionStatus.Working });

        // When
        await catalog.RefreshStatusAsync();

        // Then
        Assert.Equal(SessionStatus.Working, catalog.Find("default")!.Status["a"]);
    }

    [Fact]
    public async Task Given_a_poll_that_fails_with_a_network_error_as_the_catalog_stops_When_it_is_disposed_Then_dispose_does_not_throw()
    {
        // Given
        var source = new PollSource();
        var catalog = new SessionCatalog(source, TimeSpan.FromMilliseconds(20));
        await catalog.LoadAsync();
        await catalog.WhenIdleAsync();
        var parked = new TaskCompletionSource();
        source.Active = async ct =>
        {
            parked.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { throw new HttpRequestException("connection reset"); }
            return new Dictionary<string, SessionStatus>();
        };
        var poll = catalog.RefreshStatusAsync();
        await parked.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // When
        var error = await Record.ExceptionAsync(async () => { await catalog.DisposeAsync(); await poll.WaitAsync(TimeSpan.FromSeconds(5)); });

        // Then
        Assert.Null(error);
    }

    [Fact]
    public async Task Given_the_caller_cancels_a_status_poll_When_the_call_unwinds_Then_the_cancellation_reaches_the_caller()
    {
        // Given
        var source = new PollSource();
        await using var catalog = new SessionCatalog(source, TimeSpan.FromMilliseconds(20));
        await catalog.LoadAsync();
        await catalog.WhenIdleAsync();
        source.Active = async ct => { await Task.Delay(Timeout.Infinite, ct); return new Dictionary<string, SessionStatus>(); };
        using var cts = new CancellationTokenSource(50);

        // When
        var error = await Record.ExceptionAsync(() => catalog.RefreshStatusAsync(cts.Token));

        // Then
        Assert.IsAssignableFrom<OperationCanceledException>(error);
    }

    [Fact]
    public async Task Given_a_disposed_catalog_When_the_status_is_polled_Then_the_poll_returns_quietly()
    {
        // Given
        var source = new PollSource();
        var catalog = new SessionCatalog(source, TimeSpan.FromMilliseconds(20));
        await catalog.LoadAsync();
        await catalog.WhenIdleAsync();
        await catalog.DisposeAsync();

        // When
        var error = await Record.ExceptionAsync(() => catalog.RefreshStatusAsync());

        // Then
        Assert.Null(error);
    }
}
