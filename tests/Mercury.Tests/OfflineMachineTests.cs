using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class OfflineMachineTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("offline", false)]
    [InlineData("connecting", true)]
    [InlineData(null, true)]
    public void Given_a_machine_status_When_deciding_Then_only_offline_hides_the_list(string? status, bool shown)
    {
        // Given / When
        var show = MachineListing.ShowList(status);

        // Then
        Assert.Equal(shown, show);
    }

    [Theory]
    [InlineData(0, "connecting")]
    [InlineData(5, "connecting")]
    [InlineData(29.9, "connecting")]
    [InlineData(30, "offline")]
    [InlineData(600, "offline")]
    public void Given_a_machine_that_dropped_When_the_grace_passes_Then_reconnecting_becomes_offline(double seconds, string expected)
    {
        // Given: its list is in and the connection has been down this long
        var lost = TimeSpan.FromSeconds(seconds);

        // When
        var status = MachineListing.Settle("connecting", hadList: true, lost);

        // Then
        Assert.Equal(expected, status);
    }

    [Fact]
    public void Given_a_first_connection_still_starting_When_settling_Then_it_stays_connecting_however_long()
    {
        // Given / When
        var status = MachineListing.Settle("connecting", hadList: false, TimeSpan.FromMinutes(5));

        // Then
        Assert.Equal("connecting", status);
    }

    [Theory]
    [InlineData("offline")]
    [InlineData(null)]
    public void Given_other_statuses_When_settling_Then_they_are_unchanged(string? status)
    {
        Assert.Equal(status, MachineListing.Settle(status, hadList: true, TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void Given_a_connection_lost_time_unknown_When_settling_Then_it_stays_reconnecting()
    {
        Assert.Equal("connecting", MachineListing.Settle("connecting", hadList: true, lostFor: null));
    }

    [Theory]
    [InlineData(5, "Offline · last connected just now")]
    [InlineData(90, "Offline · last connected 1 min ago")]
    [InlineData(25 * 60, "Offline · last connected 25 min ago")]
    [InlineData(59 * 60, "Offline · last connected 59 min ago")]
    [InlineData(3600, "Offline · last connected 1 h ago")]
    [InlineData(3 * 3600, "Offline · last connected 3 h ago")]
    [InlineData(23 * 3600, "Offline · last connected 23 h ago")]
    [InlineData(86400, "Offline · last connected 1 day ago")]
    [InlineData(2 * 86400, "Offline · last connected 2 days ago")]
    public void Given_a_machine_that_was_connected_When_offline_Then_the_line_says_when(int secondsAgo, string expected)
    {
        // Given / When
        var line = MachineListing.OfflineLine(null, Now.AddSeconds(-secondsAgo), Now);

        // Then
        Assert.Equal(expected, line);
    }

    [Fact]
    public void Given_a_machine_never_connected_When_offline_Then_the_line_says_so()
    {
        Assert.Equal("Never connected", MachineListing.OfflineLine(null, null, Now));
    }

    [Fact]
    public void Given_a_reason_that_retrying_cannot_fix_When_offline_Then_the_line_is_the_reason()
    {
        Assert.Equal("The gateway refused the session token.", MachineListing.OfflineLine("The gateway refused the session token.", Now.AddHours(-1), Now));
    }

    [Fact]
    public async Task Given_a_gateway_that_connects_then_drops_When_reading_LastConnected_Then_it_is_set_on_connect_and_kept()
    {
        // Given
        var script = new ScriptedGateway();
        await using var service = script.Service();
        Assert.Null(service.LastConnected);
        var before = DateTimeOffset.UtcNow;

        // When
        await service.ConnectAsync();
        var connected = service.LastConnected;
        await Task.Delay(40);
        script.Peers[0].CloseFromPeer();
        await Task.Delay(100);

        // Then
        Assert.NotNull(connected);
        Assert.InRange(connected!.Value, before, DateTimeOffset.UtcNow);
        Assert.NotEqual(GatewayState.Connected, service.State);
        Assert.True(service.LastConnected > connected, "the drop moves it to when the link was last up");
    }
}
