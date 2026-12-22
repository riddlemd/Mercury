using Mercury.Core.Sessions;

namespace Mercury.Tests;

public class SessionCatalogTimeoutTests
{
    /// <summary>One profile whose list and status calls each time out (a <see cref="TaskCanceledException"/> the caller never asked for)
    /// or park until the caller's token is cancelled.</summary>
    private sealed class TimeoutSource : ISessionSource
    {
        public bool ListTimesOut { get; init; }
        public bool ActiveTimesOut { get; init; }
        public bool ListParks { get; init; }
        public bool ListFailsOnStop { get; init; }
        public bool ActiveParks { get; init; }
        public TaskCompletionSource Parked { get; } = new();

        private static readonly ProfileInfo Profile = new("default", "/h/default", "default", "red", true, false);

        public Task<IReadOnlyList<ProfileInfo>> ListProfilesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProfileInfo>>([Profile]);

        public async Task<SidebarPage> ListSessionsAsync(ProfileInfo profile, int limit, string? etag, CancellationToken ct)
        {
            if (ListTimesOut) throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 300 seconds elapsing.");
            if (ListFailsOnStop)
            {
                Parked.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { throw new HttpRequestException("connection reset"); }
            }
            if (ListParks)
            {
                Parked.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            return new SidebarPage([FakeSessionSource.Row("default", "a")], "t", false, false, 1);
        }

        public async Task<IReadOnlyDictionary<string, SessionStatus>> ActiveAsync(ProfileInfo profile, CancellationToken ct)
        {
            if (ActiveTimesOut) throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 300 seconds elapsing.");
            if (ActiveParks)
            {
                Parked.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            return new Dictionary<string, SessionStatus>();
        }
    }

    [Fact]
    public async Task Given_the_session_list_times_out_When_the_profile_loads_Then_it_is_loaded_with_an_error_not_loading_forever()
    {
        // Given
        await using var catalog = new SessionCatalog(new TimeoutSource { ListTimesOut = true }, TimeSpan.FromMilliseconds(20));

        // When
        await catalog.LoadAsync();
        await catalog.WhenIdleAsync();

        // Then
        var profile = catalog.Find("default")!;
        Assert.True(profile.Loaded);
        Assert.Equal("the machine didn't answer in time", profile.Error);
    }

    [Fact]
    public async Task Given_the_status_call_times_out_When_the_profile_loads_Then_its_rows_still_show_without_an_error()
    {
        // Given
        await using var catalog = new SessionCatalog(new TimeoutSource { ActiveTimesOut = true }, TimeSpan.FromMilliseconds(20));

        // When
        await catalog.LoadAsync();
        await catalog.WhenIdleAsync();

        // Then
        var profile = catalog.Find("default")!;
        Assert.Equal(["a"], profile.Rows.Select(r => r.Id));
        Assert.Null(profile.Error);
    }

    [Fact]
    public async Task Given_a_fetch_that_fails_with_a_network_error_as_it_stops_When_the_catalog_is_disposed_Then_dispose_does_not_throw()
    {
        // Given
        var source = new TimeoutSource { ListFailsOnStop = true };
        var catalog = new SessionCatalog(source, TimeSpan.FromMilliseconds(20));
        var load = catalog.LoadAsync();
        await source.Parked.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // When
        var error = await Record.ExceptionAsync(async () => { await catalog.DisposeAsync(); await load; });

        // Then
        Assert.Null(error);
    }

    [Fact]
    public async Task Given_a_fetch_in_flight_When_the_catalog_is_disposed_Then_it_stops_quietly_without_recording_an_error()
    {
        // Given
        var source = new TimeoutSource { ListParks = true };
        var catalog = new SessionCatalog(source, TimeSpan.FromMilliseconds(20));
        var load = catalog.LoadAsync();
        await source.Parked.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // When
        await catalog.DisposeAsync();
        await load;

        // Then
        Assert.Null(catalog.Find("default")!.Error);
        Assert.False(catalog.Find("default")!.Loaded);
    }

    [Fact]
    public async Task Given_a_status_call_in_flight_When_the_catalog_is_disposed_Then_the_refresh_stops_without_loading_the_profile()
    {
        // Given
        var source = new TimeoutSource { ActiveParks = true };
        var catalog = new SessionCatalog(source, TimeSpan.FromMilliseconds(20));
        var load = catalog.LoadAsync();
        await source.Parked.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // When
        await catalog.DisposeAsync();
        await load;

        // Then
        Assert.False(catalog.Find("default")!.Loaded);
    }
}
