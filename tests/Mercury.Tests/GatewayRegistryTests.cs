using System.Net;
using System.Text;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

/// <summary>Reversible but not plain: the file must never show a secret as typed.</summary>
internal sealed class FakeSecretBox : ISecretBox
{
    public byte[] Encrypt(string plain) => [.. Encoding.UTF8.GetBytes(plain).Select(b => (byte)(b ^ 0x5A))];
    public string Decrypt(byte[] sealedBytes) => Encoding.UTF8.GetString([.. sealedBytes.Select(b => (byte)(b ^ 0x5A))]);
}

public class GatewayRegistryTests
{
    private static GatewayInput Input(string label = "Homelab", string url = "http://gpubox:9119", string? token = "tok-1",
        params (string, string?)[] headers) =>
        new(label, url, token, [.. headers.Select(h => new KeyValuePair<string, string?>(h.Item1, h.Item2))]);

    private static GatewayRegistry Fresh(string? path = null) => new(path, new FakeSecretBox());

    [Theory]
    [InlineData("gpubox:9119", "http://gpubox:9119")]
    [InlineData("  https://gpubox:9119/hermes/  ", "https://gpubox:9119/hermes")]
    [InlineData("http://gpubox:9119/?x=1#top", "http://gpubox:9119")]
    public void Given_a_pasted_address_When_normalized_Then_it_becomes_a_base_url(string raw, string url)
    {
        // Given / When / Then
        Assert.Equal(url, GatewayRegistry.NormalizeUrl(raw));
    }

    [Theory]
    [InlineData("")]
    [InlineData("ftp://gpubox")]
    [InlineData("http://user:pw@gpubox:9119")]
    public void Given_an_address_that_is_not_an_http_url_When_normalized_Then_there_is_none(string raw)
    {
        // Given / When / Then
        Assert.Null(GatewayRegistry.NormalizeUrl(raw));
    }

    [Fact]
    public void Given_names_When_made_ids_Then_they_are_slugs_unique_and_never_local()
    {
        // Given / When / Then
        Assert.Equal("work-laptop", GatewayRegistry.IdFor("  Work Laptop! ", []));
        Assert.Equal("work-laptop-2", GatewayRegistry.IdFor("Work laptop", ["work-laptop"]));
        Assert.Equal("local-2", GatewayRegistry.IdFor("Local", []));
        Assert.Equal("gateway", GatewayRegistry.IdFor("✨", []));
    }

    [Fact]
    public void Given_a_valid_gateway_When_added_Then_it_is_listed_and_its_target_carries_token_and_headers()
    {
        // Given
        var registry = Fresh();

        // When
        var added = registry.Add(Input(headers: ("CF-Access-Client-Id", "abc")));

        // Then
        Assert.Equal(("homelab", "Homelab", "http://gpubox:9119", true), (added.Id, added.Label, added.Url, added.HasToken));
        Assert.Equal(["CF-Access-Client-Id"], added.HeaderNames);
        var target = registry.TargetFor("homelab")!;
        Assert.Equal(("tok-1", "abc"), (target.SessionToken, target.Headers!["cf-access-client-id"]));
    }

    [Theory]
    [InlineData("", "http://a:1", "tok", "Give the gateway a name.")]
    [InlineData("This device", "http://a:1", "tok", "“This device” is the name of this Mac's own gateway.")]
    [InlineData("A", "not a url at all", "tok", "The address must be an http:// or https:// URL, for example http://host:9119.")]
    [InlineData("A", "http://a:1", "  ", "Paste the gateway's session token.")]
    public void Given_a_bad_form_When_added_Then_it_is_refused_with_the_reason(string label, string url, string token, string reason)
    {
        // Given
        var registry = Fresh();

        // When
        var error = Assert.Throws<GatewayValidationException>(() => registry.Add(Input(label, url, token)));

        // Then
        Assert.Equal(reason, error.Message);
        Assert.Empty(registry.Gateways);
    }

    [Fact]
    public void Given_a_name_over_the_limit_When_added_Then_it_is_refused()
    {
        // Given / When / Then
        Assert.Throws<GatewayValidationException>(() => Fresh().Add(Input(new string('x', 65))));
    }

    [Fact]
    public void Given_a_registered_gateway_When_another_takes_its_name_or_address_Then_it_is_refused()
    {
        // Given
        var registry = Fresh();
        registry.Add(Input());

        // When / Then
        Assert.Contains("already exists", Assert.Throws<GatewayValidationException>(() => registry.Add(Input("homelab", "http://other:1"))).Message);
        Assert.Contains("“Homelab”", Assert.Throws<GatewayValidationException>(() => registry.Add(Input("Other", "HTTP://GPUBOX:9119/"))).Message);
    }

    [Theory]
    [InlineData("Authorization")]
    [InlineData("cookie")]
    [InlineData("X-Hermes-Session-Token")]
    [InlineData("Bad Header")]
    public void Given_a_header_Hermes_manages_or_an_invalid_name_When_added_Then_it_is_refused(string name)
    {
        // Given / When / Then
        Assert.Throws<GatewayValidationException>(() => Fresh().Add(Input(headers: (name, "v"))));
    }

    [Fact]
    public void Given_a_saved_gateway_When_edited_with_a_blank_token_and_header_value_Then_both_are_kept()
    {
        // Given
        var registry = Fresh();
        registry.Add(Input(headers: [("X-Proxy", "secret"), ("X-Drop", "gone")]));

        // When
        registry.Update("homelab", Input("Home lab", "http://gpubox:9120", token: null, headers: ("X-Proxy", "  ")));

        // Then
        var target = registry.TargetFor("homelab")!;
        Assert.Equal(("tok-1", "secret", "http://gpubox:9120/"), (target.SessionToken, target.Headers!["X-Proxy"], target.BaseUrl.ToString()));
        Assert.False(target.Headers.ContainsKey("X-Drop"));
        Assert.Equal("Home lab", registry.Find("homelab")!.Label);
    }

    [Fact]
    public void Given_a_header_value_with_line_breaks_When_saved_Then_they_are_stripped()
    {
        // Given / When
        var registry = Fresh();
        registry.Add(Input(headers: ("X-Proxy", "a\r\nb")));

        // Then
        Assert.Equal("ab", registry.TargetFor("homelab")!.Headers!["X-Proxy"]);
    }

    [Fact]
    public void Given_a_saved_registry_When_reloaded_Then_gateways_return_and_no_secret_is_in_the_file_as_typed()
    {
        // Given
        var path = Path.Combine(Path.GetTempPath(), $"mercury-gateways-{Guid.NewGuid():N}.json");
        try
        {
            var events = 0;
            var registry = Fresh(path);
            registry.Changed += () => events++;
            registry.Add(Input(token: "very-secret-token", headers: ("X-Proxy", "proxy-secret")));

            // When
            var reloaded = Fresh(path);

            // Then
            Assert.Equal("very-secret-token", reloaded.TargetFor("homelab")!.SessionToken);
            var text = File.ReadAllText(path);
            Assert.DoesNotContain("very-secret-token", text);
            Assert.DoesNotContain("proxy-secret", text);
            if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            Assert.Equal(1, events);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Given_a_gateway_When_removed_Then_it_is_gone_and_its_target_too()
    {
        // Given
        var registry = Fresh();
        registry.Add(Input());

        // When
        registry.Remove("homelab");

        // Then
        Assert.Empty(registry.Gateways);
        Assert.Null(registry.TargetFor("homelab"));
    }
}

public class RemoteTransportTests
{
    private sealed class Recorder(HttpStatusCode status, string body, string? contentType = "application/json") : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Last = request;
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, contentType ?? "text/plain") };
            return Task.FromResult(response);
        }
    }

    private static GatewayTarget.Remote Target(string url = "http://gpubox:9119/hermes") =>
        new(new Uri(url), "tok-1", new Dictionary<string, string> { ["CF-Access-Client-Id"] = "abc" });

    [Fact]
    public async Task Given_a_remote_When_a_route_is_read_Then_the_token_and_extra_headers_ride_along_under_the_base_path()
    {
        // Given
        var handler = new Recorder(HttpStatusCode.OK, """{"ok":true}""");
        using var client = new RemoteHttpClient(Target(), handler);

        // When
        var response = await client.GetAsync("/api/profiles?x=1", profileHome: null);

        // Then
        Assert.Equal("http://gpubox:9119/hermes/api/profiles?x=1", handler.Last!.RequestUri!.ToString());
        Assert.Equal("tok-1", handler.Last.Headers.GetValues("X-Hermes-Session-Token").Single());
        Assert.Equal("abc", handler.Last.Headers.GetValues("CF-Access-Client-Id").Single());
        Assert.True(response.Body!["ok"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, """{"detail":"session_expired"}""")]
    [InlineData(HttpStatusCode.Forbidden, """{}""")]
    [InlineData(HttpStatusCode.OK, "<html>Sign in</html>")]
    [InlineData(HttpStatusCode.Found, "")]
    public async Task Given_a_refused_credential_or_a_sign_in_page_When_read_Then_it_is_an_auth_failure(HttpStatusCode status, string body)
    {
        // Given
        using var client = new RemoteHttpClient(Target(), new Recorder(status, body));

        // When / Then
        await Assert.ThrowsAsync<GatewayAuthException>(() => client.GetAsync("/api/profiles", null));
    }

    [Fact]
    public async Task Given_a_server_error_When_read_Then_it_is_an_rpc_failure_not_an_auth_one()
    {
        // Given
        using var client = new RemoteHttpClient(Target(), new Recorder(HttpStatusCode.InternalServerError, """{"detail":"boom"}"""));

        // When
        var error = await Assert.ThrowsAsync<GatewayRpcException>(() => client.GetAsync("/api/profiles", null));

        // Then
        Assert.Equal((500, "boom"), (error.Code, error.Reason));
    }

    [Theory]
    [InlineData("//evil.example/x")]
    [InlineData("api/x")]
    public async Task Given_a_path_that_could_leave_the_gateway_When_read_Then_it_is_refused(string path)
    {
        // Given
        using var client = new RemoteHttpClient(Target(), new Recorder(HttpStatusCode.OK, "{}"));

        // When / Then
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetAsync(path, null));
    }

    [Fact]
    public void Given_a_remote_When_its_socket_address_is_built_Then_it_keeps_the_base_path_and_carries_the_token()
    {
        // Given / When
        var uri = GatewayConnector.RemoteWebSocketUri(new GatewayTarget.Remote(new Uri("https://gpubox:9119/hermes"), "a b&c"));

        // Then
        Assert.Equal("wss://gpubox:9119/hermes/api/ws?token=a%20b%26c", uri.AbsoluteUri);
    }

    [Fact]
    public void Given_a_remote_target_When_printed_Then_the_token_does_not_show()
    {
        // Given / When / Then
        Assert.DoesNotContain("tok-1", Target().ToString());
    }
}
