using Mercury.Core.Peers;

namespace Mercury.Tests;

public class PeerBindTests
{
    private const string TowerTailnet = "http://100.64.1.2:8642";

    private static Dictionary<string, MachinePeerState> Closed(string towerAddress) => new()
    {
        ["local"] = PeerWorld.State("local", PeerWorld.StudioUrl, keys: ["API_SERVER_KEY", "API_SERVER_HOST"], profileKeys: new Dictionary<string, bool> { ["scribe-mac"] = true }),
        ["g1"] = PeerWorld.State("g1", towerAddress, ApiBind.Unset, reachable: false, keys: ["API_SERVER_KEY"], profileKeys: new Dictionary<string, bool> { ["scribe-bot"] = true }),
    };

    [Theory]
    [InlineData("100.64.0.0", true)]
    [InlineData("100.100.1.2", true)]
    [InlineData("100.127.255.255", true)]
    [InlineData("100.128.0.1", false)]
    [InlineData("100.63.255.255", false)]
    [InlineData("10.0.0.1", false)]
    [InlineData("192.168.1.5", false)]
    [InlineData("tower.example.ts.net", false)]
    [InlineData("fd7a:115c:a1e0::1", false)]
    [InlineData("", false)]
    public void Given_a_host_When_asked_if_it_is_a_tailnet_address_Then_only_100_64_0_0_slash_10_counts(string host, bool expected)
    {
        Assert.Equal(expected, PeerNames.IsTailnet(host));
    }

    [Fact]
    public void Given_a_url_When_its_tailnet_host_is_taken_Then_the_host_or_null()
    {
        Assert.Equal("100.64.1.2", PeerNames.TailnetHost(TowerTailnet));
        Assert.Null(PeerNames.TailnetHost(PeerWorld.TowerUrl));
        Assert.Null(PeerNames.TailnetHost(null));
    }

    [Fact]
    public void Given_a_closed_target_on_a_tailnet_address_When_planned_with_the_default_Then_its_own_address_is_the_bind()
    {
        // When
        var plan = PeerPlanner.Plan(PeerWorld.Both, Closed(TowerTailnet));

        // Then
        var open = plan.Steps.Single(s => s.Kind == PeerStepKind.OpenServer);
        Assert.Equal("100.64.1.2", open.Value);
        Assert.Contains("100.64.1.2", open.Text);
        Assert.DoesNotContain("0.0.0.0", open.Text);
    }

    [Fact]
    public void Given_the_all_networks_setting_When_planned_Then_the_bind_is_0_0_0_0()
    {
        // When
        var plan = PeerPlanner.Plan(PeerWorld.Both, Closed(TowerTailnet), settings: new PeerSettings(PeerBindMode.AllNetworks));

        // Then
        var open = plan.Steps.Single(s => s.Kind == PeerStepKind.OpenServer);
        Assert.Equal("0.0.0.0", open.Value);
        Assert.Contains("0.0.0.0", open.Text);
    }

    [Fact]
    public void Given_a_closed_target_on_an_ordinary_address_When_planned_with_the_default_Then_it_is_blocked_with_a_reason_and_nothing_is_written_for_it()
    {
        // When
        var plan = PeerPlanner.Plan(PeerWorld.Both, Closed(PeerWorld.TowerUrl));

        // Then
        Assert.Contains(plan.Blocked, b => b.Contains("Tower") && b.Contains("Tailscale") && b.Contains("all networks", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(plan.Steps, s => s.Kind is PeerStepKind.OpenServer or PeerStepKind.RestartGateway);
        Assert.DoesNotContain(plan.Steps, s => s.PeerHostId == "g1" || s.Peer == "tower");
    }

    [Fact]
    public void Given_a_target_already_listening_on_all_networks_When_planned_with_the_default_Then_nothing_is_changed_for_it()
    {
        // When
        var plan = PeerPlanner.Plan(PeerWorld.Both, PeerWorld.Linked());

        // Then
        Assert.Empty(plan.Steps);
        Assert.Empty(plan.Blocked);
    }

    [Fact]
    public void Given_a_plan_with_a_restart_When_restarts_are_left_out_Then_every_other_step_stays()
    {
        // Given
        var plan = PeerPlanner.Plan(PeerWorld.Both, Closed(TowerTailnet));

        // When
        var without = plan.WithoutRestarts();

        // Then
        Assert.Contains(plan.Steps, s => s.Kind == PeerStepKind.RestartGateway);
        Assert.DoesNotContain(without.Steps, s => s.Kind == PeerStepKind.RestartGateway);
        Assert.Equal(plan.Steps.Count - 1, without.Steps.Count);
    }

    [Fact]
    public async Task Given_an_open_step_with_a_bind_value_When_run_Then_the_machine_is_set_to_that_value()
    {
        // Given
        var tower = new MemoryPeerMachine("tower") { Env = { [PeerNames.ServerKey] = "k" } };
        var studio = new MemoryPeerMachine("studio");
        var plan = new PeerPlan(PeerWorld.Both, [], [new PeerStep(PeerStepKind.OpenServer, "g1", "Tower", "open", Value: "100.64.1.2")], []);
        var executor = new PeerLinkExecutor(id => id == "g1" ? tower : studio, new ProbeAll(), _ => Task.FromResult(plan));

        // When
        await executor.LinkAsync(plan);

        // Then
        Assert.Equal("100.64.1.2", tower.Env[PeerNames.ServerHost]);
    }

    [Fact]
    public async Task Given_a_restart_step_When_run_Then_the_reconnect_to_that_machine_is_held_from_the_restart_until_its_api_server_answers()
    {
        // Given
        var events = new List<string>();
        var tower = new MemoryPeerMachine("tower");
        var step = new PeerStep(PeerStepKind.RestartGateway, "g1", "Tower", "restart", Url: "http://192.0.2.1:8642");
        var plan = new PeerPlan(PeerWorld.Both, [], [step], []);
        var executor = new PeerLinkExecutor(_ => tower, new OrderedProbe(events), _ => Task.FromResult(plan))
        {
            HoldReconnect = id => { events.Add("hold " + id); return new Release(events); },
        };

        // When
        var result = await executor.LinkAsync(plan);

        // Then
        Assert.True(result.Ok);
        Assert.Equal(["hold g1", "health", "release"], events);
    }

    private sealed class Release(List<string> events) : IDisposable
    {
        public void Dispose() => events.Add("release");
    }

    private sealed class OrderedProbe(List<string> events) : IPeerProbe
    {
        public Task<bool> HealthAsync(string url, CancellationToken ct) { events.Add("health"); return Task.FromResult(true); }
        public Task<PeerLookup> LookupAsync(string url, string? profile, string key, CancellationToken ct) => Task.FromResult(new PeerLookup(200, null));
    }

    private sealed class ProbeAll : IPeerProbe
    {
        public Task<bool> HealthAsync(string url, CancellationToken ct) => Task.FromResult(true);
        public Task<PeerLookup> LookupAsync(string url, string? profile, string key, CancellationToken ct) => Task.FromResult(new PeerLookup(200, null));
    }
}
