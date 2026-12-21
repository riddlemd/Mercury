using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using Mercury.Core.Groups.Store;

namespace Mercury.Tests;

/// <summary>
/// The store's writes on THIS machine go through the local ticket client (<see cref="NativeHttpClient"/>), not the remote REST
/// client. These tests pin the request shape against Hermes's own routes (<c>hermes_cli/web_routers/files.py</c>:
/// <c>POST /api/fs/write-text</c> with <c>FsWriteText {path, content}</c>, <c>POST /api/files/mkdir</c> with
/// <c>ManagedDirectoryCreate {path}</c>) with a recording handler: nothing is sent anywhere.
/// </summary>
public class LocalStoreWriteShapeTests
{
    private sealed class Recording : HttpMessageHandler
    {
        public readonly List<(HttpMethod Method, string Path, string? Ticket, string? Body)> Sent = [];
        public readonly List<(string Purpose, string? Home)> Minted = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Sent.Add((request.Method, request.RequestUri!.PathAndQuery, request.Headers.TryGetValues("X-Hermes-Gateway-Ticket", out var t) ? t.Single() : null, body));
            var answer = request.Method == HttpMethod.Get ? "{\"stamp\":\"s1\",\"mtimeMs\":1,\"size\":2,\"text\":\"x\"}" : "{\"ok\":true}";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(answer, System.Text.Encoding.UTF8, "application/json") };
        }
    }

    private static (RestMachineFiles Files, Recording Http) Make()
    {
        var http = new Recording();
        var endpoint = new GatewayEndpoint { ApiOrigin = "http://127.0.0.1:9", InstanceId = "i", ProfileId = "/h", RuntimeProtocol = 1, Capabilities = ["session-authority-v1"] };
        var rest = new NativeHttpClient(endpoint, http, (e, purpose, _) => { http.Minted.Add((purpose, e.ProfileId)); return Task.FromResult($"ticket-{http.Minted.Count}"); });
        return (new RestMachineFiles(rest), http);
    }

    [Fact]
    public async Task Given_the_local_ticket_client_When_a_file_is_written_Then_it_posts_path_and_content_to_fs_write_text_with_a_native_http_ticket()
    {
        // Given
        var (files, http) = Make();

        // When
        await files.WriteTextAsync("/h/mercury/groups/studio-abc123/group.md", "---\ngroup: Studio\n---\n");

        // Then
        var sent = Assert.Single(http.Sent);
        Assert.Equal((HttpMethod.Post, "/api/fs/write-text", "ticket-1"), (sent.Method, sent.Path, sent.Ticket));
        var body = JsonNode.Parse(sent.Body!)!.AsObject();
        Assert.Equal(["content", "path"], body.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Equal("/h/mercury/groups/studio-abc123/group.md", body["path"]!.GetValue<string>());
        Assert.Equal("---\ngroup: Studio\n---\n", body["content"]!.GetValue<string>());
        Assert.Equal(("native-http", "/h"), Assert.Single(http.Minted));
    }

    [Fact]
    public async Task Given_the_local_ticket_client_When_a_folder_is_made_Then_it_posts_only_the_path_to_files_mkdir_before_any_write()
    {
        // Given
        var (files, http) = Make();

        // When
        await files.MkdirAsync("/h/mercury/groups/studio-abc123");
        await files.WriteTextAsync("/h/mercury/groups/studio-abc123/meta.json", "{}");

        // Then
        Assert.Equal(["/api/files/mkdir", "/api/fs/write-text"], http.Sent.Select(s => s.Path));
        var mkdir = JsonNode.Parse(http.Sent[0].Body!)!.AsObject();
        Assert.Equal(["path"], mkdir.Select(p => p.Key));
        Assert.Equal("/h/mercury/groups/studio-abc123", mkdir["path"]!.GetValue<string>());
        Assert.All(http.Minted, m => Assert.Equal("native-http", m.Purpose));
        Assert.Equal(2, http.Sent.Select(s => s.Ticket).Distinct().Count());
    }

    [Fact]
    public async Task Given_the_local_ticket_client_When_a_file_is_read_or_stat_ed_Then_the_path_is_percent_encoded_in_the_query_of_a_get()
    {
        // Given
        var (files, http) = Make();

        // When
        await files.StatAsync("/h/mercury/groups/a b/group.md");
        await files.ReadTextAsync("/h/mercury/groups/a b/group.md");

        // Then
        Assert.Equal([HttpMethod.Get, HttpMethod.Get], http.Sent.Select(s => s.Method));
        Assert.Equal(["/api/fs/stat?path=%2Fh%2Fmercury%2Fgroups%2Fa%20b%2Fgroup.md", "/api/fs/read-text?path=%2Fh%2Fmercury%2Fgroups%2Fa%20b%2Fgroup.md"], http.Sent.Select(s => s.Path));
        Assert.All(http.Sent, s => Assert.Null(s.Body));
    }
}
