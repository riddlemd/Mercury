using Mercury.Core.Chat;
using Mercury.Core.Gateway;
using Mercury.Core.Sessions;
using Mercury.Core.Tabs;

namespace Mercury.Tests;

public class RemoteFileTests
{
    [Theory]
    [InlineData(404, null, "Not on Blinky any more")]
    [InlineData(413, "File too large", "Too large to bring over from Blinky")]
    [InlineData(403, "Path outside roots", "Blinky won't hand that file over")]
    [InlineData(500, "boom", "Couldn't get it from Blinky: boom")]
    public void Given_a_refusal_When_it_is_worded_Then_it_says_plainly_what_the_machine_said(int status, string? reason, string expected)
    {
        // When
        var text = RemoteFile.Problem(new RemoteRead(null, status, reason), "Blinky");

        // Then
        Assert.Equal(expected, text);
    }

    [Fact]
    public void Given_no_answer_at_all_When_it_is_worded_Then_the_machine_is_not_connected()
    {
        // When
        var text = RemoteFile.Problem(new RemoteRead(null), "Blinky");

        // Then
        Assert.Equal("Blinky isn't connected", text);
    }

    [Theory]
    [InlineData("/home/me/shot.PNG", true)]
    [InlineData("C:\\Users\\me\\pic.webp", true)]
    [InlineData("file:///srv/art.svg", true)]
    [InlineData("/home/me/notes.docx", false)]
    [InlineData("/home/me/archive.zip", false)]
    public void Given_a_path_When_asked_for_a_thumbnail_Then_only_images_are_read_over(string path, bool expected)
    {
        // When / Then
        Assert.Equal(expected, RemoteFile.IsImage(path));
    }

    [Fact]
    public void Given_a_remote_path_When_its_copy_is_placed_Then_it_keeps_the_name_under_the_machine_and_is_stable()
    {
        // Given
        var root = Path.Combine("cache", "remote");

        // When
        var first = RemoteFile.CachePath(root, "blinky-1", "/home/me/report.docx");
        var again = RemoteFile.CachePath(root, "blinky-1", "/home/me/report.docx");
        var other = RemoteFile.CachePath(root, "blinky-1", "/srv/report.docx");

        // Then
        Assert.Equal(first, again);
        Assert.NotEqual(first, other);
        Assert.Equal("report.docx", Path.GetFileName(first));
        Assert.StartsWith(Path.Combine(root, "blinky-1"), first);
    }

    [Theory]
    [InlineData("C:\\Users\\me\\Sheet 1.xlsx", "Sheet 1.xlsx")]
    [InlineData("/srv/a/../b/c.txt", "c.txt")]
    [InlineData("/srv/dir/", "dir")]
    [InlineData("..", "file")]
    [InlineData("/srv/we:ird?.txt", "we_ird_.txt")]
    public void Given_any_remote_path_When_its_copy_is_named_Then_the_name_is_one_safe_file_name(string path, string expected)
    {
        // When
        var name = Path.GetFileName(RemoteFile.CachePath("root", "m", path));

        // Then
        Assert.Equal(expected, name);
    }

    [Fact]
    public async Task Given_another_agents_chat_When_its_file_is_read_Then_the_query_names_the_profile_and_a_refusal_keeps_its_status()
    {
        // Given: the gateway looks a chat up in its default profile unless told otherwise
        var gateway = new ScriptedGateway();
        await using var service = gateway.Service();
        await service.ConnectAsync();
        var rest = new RecordingRest("r");
        await using var chats = new ChatsService(service, new TabStore(), makeRest: _ => rest);

        // When
        await chats.ReadDataUrlAsync("khost", "C:/a b.png", "s1");
        await chats.ReadDataUrlAsync("default", "/x.png", null);
        rest.Throw = new GatewayRpcException("GET /api/fs/read-data-url", 404, "Session not found");
        var refused = await chats.ReadDataUrlAsync("khost", "/gone.txt", "s1");

        // Then
        Assert.Equal("/api/fs/read-data-url?path=C%3A%2Fa%20b.png&session_id=s1&profile=khost", rest.Reads[0]);
        Assert.Equal("/api/fs/read-data-url?path=%2Fx.png", rest.Reads[1]);
        Assert.Equal((404, "Session not found"), (refused.Status, refused.Reason));
        Assert.False(refused.Ok);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(answer(request));
        }
    }

    private static RemoteHttpClient Client(Handler handler) =>
        new(new GatewayTarget.Remote(new Uri("http://blinky:9119"), "tok", null), handler);

    [Fact]
    public async Task Given_a_remote_file_When_downloaded_Then_its_bytes_stream_in_and_a_refusal_keeps_its_reason()
    {
        // Given
        var bytes = Enumerable.Range(0, 3_000_000).Select(i => (byte)i).ToArray();
        var handler = new Handler(r => r.RequestUri!.Query.Contains("gone")
            ? new HttpResponseMessage(System.Net.HttpStatusCode.NotFound) { Content = new StringContent("""{"detail":"File not found"}""") }
            : new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        using var client = Client(handler);
        using var sink = new MemoryStream();

        // When
        await client.DownloadAsync("/api/fs/download?path=big.bin", null, sink);
        var refused = await Assert.ThrowsAsync<GatewayRpcException>(() => client.DownloadAsync("/api/fs/download?path=gone", null, new MemoryStream()));

        // Then
        Assert.Equal(bytes, sink.ToArray());
        Assert.Equal((404, "File not found"), (refused.Code, refused.Reason));
    }

    [Fact]
    public async Task Given_a_connection_that_cannot_stream_When_a_file_is_downloaded_Then_it_answers_501_for_the_data_url_fallback()
    {
        // Given
        var gateway = new ScriptedGateway();
        await using var service = gateway.Service();
        await service.ConnectAsync();
        var rest = new RecordingRest("r");
        await using var chats = new ChatsService(service, new TabStore(), makeRest: _ => rest);

        // When
        var result = await chats.DownloadAsync("khost", "/x.zip", "s1", new MemoryStream());

        // Then
        Assert.Equal(501, result.Status);
    }
}
