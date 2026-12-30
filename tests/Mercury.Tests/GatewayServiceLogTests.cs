using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class GatewayServiceLogTests
{
    private static List<string> Capture(GatewayService service)
    {
        List<string> lines = [];
        service.Logged += line => { lock (lines) lines.Add(line); };
        return lines;
    }

    private static string[] Snapshot(List<string> lines)
    {
        lock (lines) return [.. lines];
    }

    // Times vary run to run: "took=0.0s" etc. become "took=T".
    private static string Shape(string line) => System.Text.RegularExpressions.Regex.Replace(line, @"(took|up|down)=[0-9hms.]+", "$1=T");

    [Fact]
    public async Task Given_a_gateway_that_fails_twice_When_it_is_kept_connected_Then_each_attempt_writes_one_line_with_its_number_and_the_pause_after_it()
    {
        // Given
        var gateway = new ScriptedGateway(new GatewayConnectException("refused"), new GatewayConnectException("refused"));
        await using var service = gateway.Service();
        var lines = Capture(service);

        // When
        service.KeepConnected();
        Assert.True(await ScriptedGateway.UntilAsync(() => service.State == GatewayState.Connected));

        // Then
        Assert.Equal([
            "gateway attempt=1 result=failed took=T next=1.0s error=\"refused\"",
            "gateway attempt=2 result=failed took=T next=2.0s error=\"refused\"",
            "gateway attempt=3 result=connected took=T",
        ], Snapshot(lines).Select(Shape));
    }

    [Fact]
    public async Task Given_a_live_link_When_it_drops_and_comes_back_Then_the_drop_says_how_long_it_was_up_and_attempts_count_from_one_again()
    {
        // Given
        var gateway = new ScriptedGateway(new GatewayConnectException("refused"));
        await using var service = gateway.Service();
        var lines = Capture(service);
        service.KeepConnected();
        Assert.True(await ScriptedGateway.UntilAsync(() => service.State == GatewayState.Connected));

        // When
        gateway.Peers[0].CloseFromPeer();
        Assert.True(await ScriptedGateway.UntilAsync(() => service.State == GatewayState.Connected && gateway.Peers.Count == 2));

        // Then
        Assert.Equal([
            "gateway attempt=1 result=failed took=T next=1.0s error=\"refused\"",
            "gateway attempt=2 result=connected took=T",
            "gateway dropped up=T",
            "gateway attempt=1 result=connected took=T down=T",
        ], Snapshot(lines).Select(Shape).Select(l => l.StartsWith("gateway dropped", StringComparison.Ordinal) ? "gateway dropped up=T" : l));
    }

    [Fact]
    public async Task Given_a_retry_pause_running_When_a_nudge_cuts_it_short_Then_the_next_attempt_says_so()
    {
        // Given
        var gateway = new ScriptedGateway(new GatewayConnectException("asleep")) { PausesBlock = true };
        await using var service = gateway.Service();
        var lines = Capture(service);
        service.KeepConnected();
        Assert.True(await ScriptedGateway.UntilAsync(() => gateway.Pauses.Count == 1));

        // When
        service.Nudge();
        Assert.True(await ScriptedGateway.UntilAsync(() => service.State == GatewayState.Connected));

        // Then
        Assert.Equal([
            "gateway attempt=1 result=failed took=T next=1.0s error=\"asleep\"",
            "gateway attempt=2 result=connected took=T nudged",
        ], Snapshot(lines).Select(Shape));
    }

    [Fact]
    public async Task Given_a_refused_token_When_the_attempt_is_written_Then_its_pause_is_the_slow_auth_retry()
    {
        // Given
        var gateway = new ScriptedGateway(new GatewayAuthException("401")) { PausesBlock = true };
        await using var service = gateway.Service();
        var lines = Capture(service);

        // When
        service.KeepConnected();
        Assert.True(await ScriptedGateway.UntilAsync(() => gateway.Pauses.Count == 1));

        // Then
        Assert.Equal(["gateway attempt=1 result=refused took=T next=2m00s error=\"The gateway refused the session token.\""], Snapshot(lines).Select(Shape));
    }

    [Fact]
    public async Task Given_a_single_connect_outside_the_retry_loop_When_it_succeeds_Then_one_line_without_a_pause_is_written()
    {
        // Given
        var gateway = new ScriptedGateway();
        await using var service = gateway.Service();
        var lines = Capture(service);

        // When
        await service.ConnectAsync();

        // Then
        Assert.Equal(["gateway attempt=1 result=connected took=T"], Snapshot(lines).Select(Shape));
    }

    [Fact]
    public async Task Given_a_nudged_attempt_that_fails_When_the_next_one_runs_after_its_full_pause_Then_only_the_nudged_one_says_so()
    {
        // Given
        var gateway = new ScriptedGateway(new GatewayConnectException("asleep"), new GatewayConnectException("asleep")) { PausesBlock = true };
        await using var service = gateway.Service();
        var lines = Capture(service);
        service.KeepConnected();
        Assert.True(await ScriptedGateway.UntilAsync(() => gateway.Pauses.Count == 1));
        gateway.PausesBlock = false;

        // When
        service.Nudge();
        Assert.True(await ScriptedGateway.UntilAsync(() => service.State == GatewayState.Connected));

        // Then
        Assert.Equal([
            "gateway attempt=1 result=failed took=T next=1.0s error=\"asleep\"",
            "gateway attempt=2 result=failed took=T nudged next=2.0s error=\"asleep\"",
            "gateway attempt=3 result=connected took=T",
        ], Snapshot(lines).Select(Shape));
    }

    [Fact]
    public async Task Given_a_single_connect_outside_the_retry_loop_When_it_fails_Then_one_line_without_a_pause_is_written()
    {
        // Given
        var gateway = new ScriptedGateway(new GatewayConnectException("refused"));
        await using var service = gateway.Service();
        var lines = Capture(service);

        // When
        await service.ConnectAsync();

        // Then
        Assert.Equal(["gateway attempt=1 result=failed took=T error=\"refused\""], Snapshot(lines).Select(Shape));
    }
}
