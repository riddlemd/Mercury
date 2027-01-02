using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;
using Mercury.Core.Sessions;
using Mercury.Core.Tabs;
using Xunit.Abstractions;

namespace Mercury.Tests;

/// <summary>Runs only with MERCURY_LIVE_GATEWAY=1: a real reconnect to this machine's gateway, reading one stored chat
/// (nothing is sent to it; its subscription is dropped at the end).</summary>
public class LiveClientHelloTests(ITestOutputHelper output)
{
    [LiveFact]
    public async Task Given_an_open_stored_chat_When_the_local_gateway_connection_is_replaced_Then_client_hello_catches_it_up_and_nothing_shows_twice()
    {
        // Given
        await using var service = new GatewayService(new GatewayTarget.Local());
        await service.ConnectAsync();
        Assert.Equal(GatewayState.Connected, service.State);
        var ready = await service.Channel!.Ready;
        output.WriteLine($"ready resumed_handshake={ready?["resumed_handshake"]} replay_paging={ready?["replay_paging"]}");
        // The first profile with a stored chat (the launch profile may have none).
        var profiles = await service.Channel.RequestAsync("profiles.list", new JsonObject());
        var names = (profiles?["profiles"] as JsonArray ?? []).OfType<JsonObject>().Select(p => p["name"]?.GetValue<string>()).OfType<string>().Prepend("default").Distinct();
        string? profile = null, stored = null;
        foreach (var name in names)
        {
            var p = new JsonObject { ["scope"] = "stored", ["limit"] = 5 };
            if (name != "default") p["profile"] = name;
            var list = await service.Channel.RequestAsync("session.list", p);
            stored = (list?["sessions"] as JsonArray ?? []).OfType<JsonObject>().Select(r => r["session_id"]?.GetValue<string>()).FirstOrDefault(id => id is not null);
            if (stored is not null) { profile = name; break; }
        }
        Assert.NotNull(stored);
        var tabs = new TabStore();
        using var hub = new ChatHub(service, tabs);
        var session = hub.Get(tabs.OpenSession(new SessionRef(profile!, stored!), "Live").Id)!;
        await session.OpenAsync();
        Assert.True(await ScriptedGateway.UntilAsync(() => session.State == ChatLoadState.Ready && session.SubscriptionId is not null, 20000));
        var before = session.Messages.Select(m => m.Id).ToList();
        var first = session.Messages.FirstOrDefault();
        var cursor = session.ReconnectCursor();
        var subscription = session.SubscriptionId;
        output.WriteLine($"chat {profile}/{stored}: {before.Count} bubbles, cursor {cursor}");

        // When
        await service.ConnectAsync();
        Assert.True(await ScriptedGateway.UntilAsync(() => session.SubscriptionId is { } s && s != subscription && session.State == ChatLoadState.Ready, 20000));
        var after = session.Messages.Select(m => m.Id).ToList();
        output.WriteLine($"hello answered={service.Channel!.HelloAnswered}; {after.Count} bubbles; same first bubble={ReferenceEquals(first, session.Messages.FirstOrDefault())}; cursor {session.ReconnectCursor()}");
        await session.DetachAsync();

        // Then
        Assert.NotNull(cursor);
        Assert.True(service.Channel.HelloAnswered);
        Assert.Equal(before, after);
        Assert.Equal(after.Count, after.Distinct().Count());
        if (first is not null) Assert.Same(first, session.Messages[0]);
    }
}
