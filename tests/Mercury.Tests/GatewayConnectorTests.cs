using Mercury.Core.Gateway;

namespace Mercury.Tests;

public sealed class GatewayConnectorTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mercury-tests-").FullName;
    private readonly List<string> _ensured = [];
    private readonly List<string> _dialed = [];

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private EndpointCache Cache() => new(Path.Combine(_dir, "endpoints.json"));

    private static GatewayEndpoint Endpoint(string instance) => new()
    {
        ApiOrigin = "http://127.0.0.1:1", InstanceId = instance, ProfileId = "/p", RuntimeProtocol = 1, Capabilities = ["session-authority-v1"],
    };

    /// <summary>Ensure answers <paramref name="current"/>; only that instance accepts a dial.</summary>
    private GatewayConnector Connector(EndpointCache cache, string current) => new(cache,
        ensure: (_, _) => { _ensured.Add(current); return Task.FromResult(new GatewayEnsureResult { State = "ready", Endpoint = Endpoint(current) }); },
        dialLocal: (endpoint, _) =>
        {
            _dialed.Add(endpoint.InstanceId);
            if (endpoint.InstanceId != current) throw new GatewayConnectException("Gateway ticket control socket missing");
            var peer = new FakeTransport();
            peer.AutoAnswer();
            peer.PushReady();
            return Task.FromResult<IMessageTransport>(peer);
        });

    [Fact]
    public async Task Given_no_cached_endpoint_When_connecting_Then_it_ensures_once_and_caches_the_answer()
    {
        // Given
        var cache = Cache();

        // When
        await using var channel = await Connector(cache, "A").ConnectAsync(new GatewayTarget.Local());

        // Then
        Assert.Equal(["A"], _ensured);
        Assert.Equal("A", cache.Load(null)?.InstanceId);
    }

    [Fact]
    public async Task Given_a_cached_live_owner_When_connecting_Then_it_dials_it_without_ensuring()
    {
        // Given
        var cache = Cache();
        cache.Save(null, Endpoint("A"));

        // When
        await using var channel = await Connector(cache, "A").ConnectAsync(new GatewayTarget.Local());

        // Then
        Assert.Empty(_ensured);
        Assert.Equal(["A"], _dialed);
    }

    [Fact]
    public async Task Given_a_cached_owner_that_is_gone_When_connecting_Then_it_re_ensures_once_and_caches_the_new_owner()
    {
        // Given
        var cache = Cache();
        cache.Save(null, Endpoint("old"));

        // When
        await using var channel = await Connector(cache, "new").ConnectAsync(new GatewayTarget.Local());

        // Then
        Assert.Equal(["old", "new"], _dialed);
        Assert.Equal(["new"], _ensured);
        Assert.Equal("new", cache.Load(null)?.InstanceId);
    }

    [Fact]
    public void Given_endpoints_for_two_profiles_When_loading_one_Then_each_profile_keeps_its_own()
    {
        // Given
        var cache = Cache();
        cache.Save(null, Endpoint("root"));
        cache.Save("work", Endpoint("work"));

        // When
        var (root, work) = (cache.Load(null), cache.Load("work"));

        // Then
        Assert.Equal(("root", "work"), (root?.InstanceId, work?.InstanceId));
    }

    [Fact]
    public void Given_a_corrupt_cache_file_When_loading_Then_it_reads_as_empty()
    {
        // Given
        File.WriteAllText(Path.Combine(_dir, "endpoints.json"), "{not json");

        // When
        var endpoint = Cache().Load(null);

        // Then
        Assert.Null(endpoint);
    }
}
