using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class GatewayConnectionLogTests
{
    private static readonly GatewayTarget.Remote Studio = new(new Uri("https://user:pw@studio.example:9119/base/?token=s3cret-token"), "s3cret-token",
        new Dictionary<string, string> { ["CF-Access-Client-Secret"] = "proxy-secret" });

    [Theory]
    [InlineData(0.84, "0.8s")]
    [InlineData(15, "15.0s")]
    [InlineData(59.96, "60.0s")]
    [InlineData(60, "1m00s")]
    [InlineData(252, "4m12s")]
    [InlineData(3600, "1h00m")]
    [InlineData(7385, "2h03m")]
    [InlineData(200_000, "55h33m")]
    public void Given_a_duration_When_it_is_written_Then_it_reads_in_the_largest_useful_units(double seconds, string expected)
    {
        // When
        var text = GatewayConnectionLog.Span(TimeSpan.FromSeconds(seconds));

        // Then
        Assert.Equal(expected, text);
    }

    [Fact]
    public void Given_a_failed_attempt_with_a_pause_after_it_When_it_is_written_Then_one_line_names_its_number_result_time_pause_and_error()
    {
        // When
        var line = GatewayConnectionLog.Attempt(3, "failed", TimeSpan.FromSeconds(15), "No answer within 15 s; the machine may be asleep or offline.",
            next: TimeSpan.FromSeconds(30), afterNudge: false, down: null, Studio);

        // Then
        Assert.Equal("gateway attempt=3 result=failed took=15.0s next=30.0s error=\"No answer within 15 s; the machine may be asleep or offline.\"", line);
    }

    [Fact]
    public void Given_a_connect_right_after_a_nudge_When_it_is_written_Then_it_says_the_nudge_cut_the_wait_and_how_long_the_link_was_down()
    {
        // When
        var line = GatewayConnectionLog.Attempt(4, "connected", TimeSpan.FromMilliseconds(820), null, next: null, afterNudge: true, down: TimeSpan.FromSeconds(252), Studio);

        // Then
        Assert.Equal("gateway attempt=4 result=connected took=0.8s nudged down=4m12s", line);
    }

    [Fact]
    public void Given_a_live_link_that_ends_When_it_is_written_Then_it_says_how_long_it_was_up_and_why()
    {
        // When
        var line = GatewayConnectionLog.Drop(TimeSpan.FromSeconds(7385), "socket closed", Studio);

        // Then
        Assert.Equal("gateway dropped up=2h03m error=\"socket closed\"", line);
    }

    [Fact]
    public void Given_a_drop_with_no_reason_When_it_is_written_Then_no_empty_error_is_written()
    {
        // When
        var line = GatewayConnectionLog.Drop(TimeSpan.FromSeconds(5), null, new GatewayTarget.Local());

        // Then
        Assert.Equal("gateway dropped up=5.0s", line);
    }

    [Theory]
    [InlineData("Unable to connect to wss://studio.example:9119/api/ws?token=s3cret-token now")]
    [InlineData("refused s3cret-token")]
    [InlineData("upgrade failed for https://user:pw@studio.example:9119/x?a=1&token=abc&b=2")]
    [InlineData("header CF-Access-Client-Secret: proxy-secret rejected")]
    [InlineData("ticket=abc123 refused")]
    public void Given_an_error_that_carries_a_secret_or_an_address_When_it_is_written_Then_only_the_host_remains(string error)
    {
        // When
        var line = GatewayConnectionLog.Attempt(1, "failed", TimeSpan.FromSeconds(1), error, null, false, null, Studio);

        // Then
        Assert.DoesNotContain("s3cret", line);
        Assert.DoesNotContain("proxy-secret", line);
        Assert.DoesNotContain("abc", line);
        Assert.DoesNotContain("token=", line);
        Assert.DoesNotContain("pw@", line);
        Assert.DoesNotContain("://", line);
    }

    [Fact]
    public void Given_an_error_with_an_address_When_it_is_written_Then_the_address_reads_as_its_host_and_port()
    {
        // When
        var line = GatewayConnectionLog.Attempt(1, "failed", TimeSpan.FromSeconds(1), "Unable to connect to wss://studio.example:9119/api/ws?token=x (refused)", null, false, null, Studio);

        // Then
        Assert.EndsWith("error=\"Unable to connect to studio.example:9119 (refused)\"", line);
    }

    [Fact]
    public void Given_a_very_long_multiline_error_When_it_is_written_Then_it_stays_one_short_line()
    {
        // When
        var line = GatewayConnectionLog.Attempt(1, "failed", TimeSpan.FromSeconds(1), "first\nsecond \"quoted\"\r\n" + new string('x', 1000), null, false, null, Studio);

        // Then
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\r', line);
        Assert.Contains("first second 'quoted'", line);
        Assert.True(line.Length < 400, $"length {line.Length}");
    }

    [Fact]
    public void Given_each_kind_of_machine_When_its_log_label_is_asked_Then_a_remote_reads_as_its_host_only()
    {
        // Then
        Assert.Equal("studio.example", GatewayConnectionLog.HostLabel(Studio));
        Assert.Equal("This device", GatewayConnectionLog.HostLabel(new GatewayTarget.Local()));
    }
}
