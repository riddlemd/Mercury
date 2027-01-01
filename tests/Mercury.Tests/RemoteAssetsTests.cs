using System.Text;
using Mercury.Core.Preview;

namespace Mercury.Tests;

public class RemoteAssetsTests
{
    private static string Data(string mime, string text) => $"data:{mime};base64,{Convert.ToBase64String(Encoding.UTF8.GetBytes(text))}";

    // A remote machine's files by path; every read is recorded.
    private sealed class Machine(Dictionary<string, string> files)
    {
        public List<string> Reads { get; } = [];

        public Task<string?> Fetch(string path, CancellationToken ct)
        {
            lock (Reads) Reads.Add(path);
            return Task.FromResult(files.GetValueOrDefault(path));
        }
    }

    [Fact]
    public async Task Given_a_page_with_a_linked_stylesheet_and_image_When_inlined_Then_the_sheet_becomes_a_style_block_and_the_image_a_data_address()
    {
        // Given
        var machine = new Machine(new()
        {
            ["/srv/site/style.css"] = Data("text/css", "body { background: url('img/bg.png'); }"),
            ["/srv/site/img/bg.png"] = "data:image/png;base64,QkdQTkc=",
            ["/srv/site/logo.svg"] = "data:image/svg+xml;base64,PHN2Zy8+",
        });
        const string page = "<html><head><link rel=\"stylesheet\" href=\"style.css\"></head><body><img src=\"./logo.svg\" alt=\"x\"></body></html>";

        // When
        var html = await RemoteAssets.InlineAsync(page, "/srv/site/index.html", machine.Fetch);

        // Then
        Assert.DoesNotContain("<link", html);
        Assert.Contains("<style>body { background: url(\"data:image/png;base64,QkdQTkc=\"); }</style>", html);
        Assert.Contains("src=\"data:image/svg+xml;base64,PHN2Zy8+\"", html);
        Assert.Contains("alt=\"x\"", html);
    }

    [Fact]
    public async Task Given_web_addresses_anchors_and_scripts_When_inlined_Then_they_are_left_alone_and_never_read()
    {
        // Given
        var machine = new Machine([]);
        const string page = "<a href=\"next.html\">n</a><img src=\"https://example.com/a.png\"><img src=\"data:image/png;base64,AA==\"><a href=\"#top\">t</a><script src=\"app.js\"></script><script>var s = '<img src=\"x.png\">';</script>";

        // When
        var html = await RemoteAssets.InlineAsync(page, "/srv/index.html", machine.Fetch);

        // Then
        Assert.Equal(page, html);
        Assert.Empty(machine.Reads);
    }

    [Fact]
    public async Task Given_a_file_the_machine_cannot_hand_over_When_inlined_Then_its_reference_stays_as_written()
    {
        // Given
        var machine = new Machine([]);
        const string page = "<img src=\"missing.png\"><link rel=stylesheet href=\"gone.css\">";

        // When
        var html = await RemoteAssets.InlineAsync(page, "/srv/index.html", machine.Fetch);

        // Then
        Assert.Equal(page, html);
        Assert.Equal(["/srv/gone.css", "/srv/missing.png"], machine.Reads.Order());
    }

    [Fact]
    public async Task Given_a_windows_page_When_inlined_Then_paths_resolve_beside_it_with_forward_slashes_and_each_file_is_read_once()
    {
        // Given
        var machine = new Machine(new() { ["C:/Users/me/out/a.png"] = "data:image/png;base64,QQ==" });
        const string page = "<img src=\"a.png\"><img src=\"..\\out\\a.png\"><div style=\"background:url(a.png)\"></div>";

        // When
        var html = await RemoteAssets.InlineAsync(page, "C:\\Users\\me\\out\\page.html", machine.Fetch);

        // Then
        Assert.Equal(3, html.Split("data:image/png;base64,QQ==").Length - 1);
        Assert.Equal(["C:/Users/me/out/a.png"], machine.Reads);
    }

    [Fact]
    public async Task Given_a_sheet_that_imports_another_When_inlined_Then_the_import_is_pulled_in_and_its_urls_resolve_against_its_own_folder()
    {
        // Given
        var machine = new Machine(new()
        {
            ["/p/css/main.css"] = Data("text/css", "@import \"parts/type.css\";\nh1{color:red}"),
            ["/p/css/parts/type.css"] = Data("text/css", "@font-face{src:url(../fonts/f.woff2)}"),
            ["/p/css/fonts/f.woff2"] = "data:font/woff2;base64,RkY=",
        });
        const string page = "<link href='css/main.css' rel='stylesheet'>";

        // When
        var html = await RemoteAssets.InlineAsync(page, "/p/index.html", machine.Fetch);

        // Then
        Assert.Equal("<style>@font-face{src:url(\"data:font/woff2;base64,RkY=\")}\nh1{color:red}</style>", html);
    }

    [Fact]
    public async Task Given_a_srcset_When_inlined_Then_each_candidate_is_read_and_its_descriptor_kept()
    {
        // Given
        var machine = new Machine(new() { ["/s/a.png"] = "data:image/png;base64,QQ==", ["/s/b.png"] = "data:image/png;base64,Qg==" });

        // When
        var html = await RemoteAssets.InlineAsync("<img srcset=\"a.png 1x, b.png 2x\">", "/s/i.html", machine.Fetch);

        // Then
        Assert.Equal("<img srcset=\"data:image/png;base64,QQ== 1x, data:image/png;base64,Qg== 2x\">", html);
    }

    [Theory]
    [InlineData("/srv/site", "img/a.png", "/srv/site/img/a.png")]
    [InlineData("/srv/site", "../../../../a.png", "/a.png")]
    [InlineData("/srv/site", "/etc/x.css", "/etc/x.css")]
    [InlineData("C:/w", "sub\\b.css?v=2#x", "C:/w/sub/b.css")]
    [InlineData("/srv", "a%20b.png", "/srv/a b.png")]
    [InlineData("/srv", "file:///srv/z.png", "/srv/z.png")]
    [InlineData("/srv", "file:///C:/z.png", "C:/z.png")]
    [InlineData("/srv", "https://x.com/a.png", null)]
    [InlineData("/srv", "//cdn.x.com/a.png", null)]
    [InlineData("/srv", "mailto:a@b.c", null)]
    [InlineData("/srv", "#frag", null)]
    public void Given_a_reference_When_resolved_Then_it_is_a_path_on_the_pages_machine_or_nothing(string folder, string reference, string? expected)
    {
        // When / Then
        Assert.Equal(expected, RemoteAssets.Resolve(folder, reference));
    }

    [Fact]
    public async Task Given_more_files_than_the_budget_When_inlined_Then_reading_stops_at_the_limit()
    {
        // Given
        var files = Enumerable.Range(0, RemoteAssets.MaxAssets + 20).ToDictionary(i => $"/s/{i}.png", _ => "data:image/png;base64,QQ==");
        var machine = new Machine(files);
        var page = string.Concat(files.Keys.Select(k => $"<img src=\"{k[3..]}\">"));

        // When
        await RemoteAssets.InlineAsync(page, "/s/i.html", machine.Fetch);

        // Then
        Assert.Equal(RemoteAssets.MaxAssets, machine.Reads.Count);
    }
}
