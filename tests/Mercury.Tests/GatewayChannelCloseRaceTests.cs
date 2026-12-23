using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class GatewayChannelCloseRaceTests
{
    [Fact]
    public async Task Given_the_channel_closes_just_before_a_request_registers_When_it_is_made_Then_it_fails_at_once_and_sends_nothing()
    {
        // Given
        var peer = new FakeTransport();
        peer.AutoAnswer();
        peer.PushReady();
        await using var channel = new GatewayChannel(peer);
        await channel.StartAsync("mercury", "0.1.0");
        peer.AutoAnswerOff();
        var before = peer.AllSent.Count;
        channel.BeforeRegister = () =>
        {
            peer.CloseFromPeer();
            Assert.True(channel.Completion.Wait(TimeSpan.FromSeconds(5)));
        };

        // When
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var error = await Record.ExceptionAsync(() => channel.RequestAsync("session.list", timeout: TimeSpan.FromSeconds(3)));

        // Then
        Assert.IsType<GatewayConnectException>(error);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"fails at once, not at the timeout ({clock.Elapsed})");
        Assert.Equal(before, peer.AllSent.Count);
    }

    [Fact]
    public async Task Given_an_open_channel_When_a_request_registers_Then_it_is_sent_and_answered()
    {
        // Given
        var peer = new FakeTransport();
        peer.AutoAnswer();
        peer.PushReady();
        await using var channel = new GatewayChannel(peer);
        await channel.StartAsync("mercury", "0.1.0");
        channel.BeforeRegister = () => { };

        // When
        var result = await channel.RequestAsync("session.list", timeout: TimeSpan.FromSeconds(3));

        // Then
        Assert.NotNull(result);
    }
}
