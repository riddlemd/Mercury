using System.Text.Json.Nodes;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

/// <summary>Runs only with MERCURY_LIVE_GATEWAY=1: it talks to this machine's real Hermes gateway.</summary>
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("MERCURY_LIVE_GATEWAY") != "1")
            Skip = "set MERCURY_LIVE_GATEWAY=1 to talk to the local Hermes gateway";
    }
}

public class LiveGatewayTests
{
    [LiveFact]
    public async Task Given_the_local_gateway_When_connecting_Then_the_heartbeat_and_live_session_list_answer()
    {
        // Given
        var connector = new GatewayConnector();

        // When
        await using var channel = await connector.ConnectAsync(new GatewayTarget.Local());
        var pong = await channel.RequestAsync("gateway.ping");
        var list = await channel.RequestAsync("session.list", new JsonObject { ["limit"] = 3 });

        // Then
        Assert.True(pong?["ok"]?.GetValue<bool>());
        Assert.NotNull(list?["sessions"] as JsonArray);
    }

    [LiveFact]
    public async Task Given_a_connected_channel_When_creating_and_detaching_a_hidden_session_Then_it_is_listed_live_and_then_gone()
    {
        // Given
        await using var channel = await new GatewayConnector().ConnectAsync(new GatewayTarget.Local());

        // When
        var created = await channel.RequestAsync("session.create", new JsonObject { ["hidden"] = true, ["source"] = "gui" });
        var id = created?["session_id"]?.GetValue<string>();
        var whileOpen = await LiveIdsAsync(channel);
        // The last viewer leaving an idle session with an end_reason ends it.
        await channel.RequestAsync("session.detach", new JsonObject
        {
            ["session_id"] = id, ["subscription_id"] = created?["subscription_id"]?.GetValue<string>(), ["end_reason"] = "test_closed",
        });
        var afterClose = await LiveIdsAsync(channel);

        // Then
        Assert.False(string.IsNullOrEmpty(id));
        Assert.Contains(id, whileOpen);
        Assert.DoesNotContain(id, afterClose);
    }

    private static async Task<List<string?>> LiveIdsAsync(GatewayChannel channel)
    {
        var list = await channel.RequestAsync("session.list", new JsonObject { ["include_hidden"] = true, ["limit"] = 200 });
        return [.. (list?["sessions"] as JsonArray ?? []).Select(s => s?["session_id"]?.GetValue<string>())];
    }
}
