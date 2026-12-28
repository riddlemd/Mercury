using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using Mercury.Core.Groups.Store;

namespace Mercury.Tests;

public class MachineFilesLineEndingTests
{
    /// <summary>A Windows Hermes: write-text saves in Python's text mode (every \n becomes \r\n), read-text answers the bytes as they are.</summary>
    private sealed class WindowsHermes : IRestClient
    {
        public Dictionary<string, string> Disk { get; } = [];
        public List<string> Sent { get; } = [];

        public Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default)
        {
            var file = Uri.UnescapeDataString(path[(path.IndexOf("path=", StringComparison.Ordinal) + 5)..]);
            if (!Disk.TryGetValue(file, out var text)) throw new GatewayRpcException("GET /api/fs/read-text", 404, "not_found");
            return Task.FromResult(new RestResponse(new JsonObject { ["text"] = text, ["truncated"] = false }, null, false));
        }

        public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default)
        {
            var content = body!["content"]!.ToString();
            Sent.Add(content);
            Disk[body["path"]!.ToString()] = content.Replace("\n", "\r\n");
            return Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });
        }

        public void Dispose() { }
    }

    [Theory]
    [InlineData("a\nb\n")]
    [InlineData("a\r\nb\r\n")]
    public async Task Given_a_windows_hermes_When_a_file_is_written_and_read_back_Then_it_reads_back_as_written_in_LF(string content)
    {
        // Given
        var hermes = new WindowsHermes();
        var files = new RestMachineFiles(hermes);

        // When
        await files.WriteTextAsync("C:/h/a.md", content);
        var back = await files.ReadTextAsync("C:/h/a.md");

        // Then
        Assert.Equal("a\nb\n", back);
        Assert.Equal("a\r\nb\r\n", hermes.Disk["C:/h/a.md"]);
        Assert.DoesNotContain('\r', hermes.Sent.Single());
    }

    [Fact]
    public async Task Given_a_file_a_text_mode_save_doubled_the_CRs_in_When_it_is_read_Then_it_reads_as_LF()
    {
        // Given
        var hermes = new WindowsHermes();
        hermes.Disk["C:/h/m.json"] = "{\r\r\n  \"v\": 1\r\r\n}";
        var files = new RestMachineFiles(hermes);

        // When
        var text = await files.ReadTextAsync("C:/h/m.json");

        // Then
        Assert.Equal("{\n  \"v\": 1\n}", text);
    }
}
