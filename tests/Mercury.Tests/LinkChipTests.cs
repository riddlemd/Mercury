using System.Text.Json.Nodes;
using Mercury.Core.Chat;

namespace Mercury.Tests;

public class LinkChipTests
{
    [Fact]
    public void Given_a_pull_request_url_When_classified_Then_it_is_a_pr_chip()
    {
        // Given
        var url = "https://github.com/riddlemd/Mercury/pull/42/files#discussion_r1";

        // When
        var chip = LinkChips.Classify(url);

        // Then
        Assert.NotNull(chip);
        Assert.Equal(ChipKind.GithubPr, chip.Kind);
        Assert.Equal("riddlemd/Mercury#42", chip.Label);
        Assert.Equal("pr:riddlemd/mercury#42", chip.Key);
    }

    [Theory]
    [InlineData("https://github.com/o/r/issues/7", ChipKind.GithubIssue, "o/r#7")]
    [InlineData("https://www.github.com/o/r/pull/7/", ChipKind.GithubPr, "o/r#7")]
    [InlineData("https://linear.app/acme/issue/eng-123/fix-it", ChipKind.Linear, "ENG-123")]
    [InlineData("https://linear.app/acme/issue/ENG-9", ChipKind.Linear, "ENG-9")]
    public void Given_a_supported_url_When_classified_Then_kind_and_label_follow(string url, ChipKind kind, string label)
    {
        // Given
        // (the url)

        // When
        var chip = LinkChips.Classify(url);

        // Then
        Assert.NotNull(chip);
        Assert.Equal(kind, chip.Kind);
        Assert.Equal(label, chip.Label);
    }

    [Theory]
    [InlineData("https://github.com/o/r")]
    [InlineData("https://github.com/o/r/pull/0")]
    [InlineData("https://github.com/o/r/pull/012")]
    [InlineData("https://github.com/o/r/pull/99999999999")]
    [InlineData("https://github.com/o/r/pulls/7")]
    [InlineData("https://github.com:8443/o/r/pull/7")]
    [InlineData("https://user@github.com/o/r/pull/7")]
    [InlineData("https://evilgithub.com/o/r/pull/7")]
    [InlineData("https://github.com.evil.io/o/r/pull/7")]
    [InlineData("ftp://github.com/o/r/pull/7")]
    [InlineData("https://linear.app/acme/issue/not-an-id")]
    [InlineData("https://linear.app/acme/project/ENG-1")]
    [InlineData("https://linear.app/acme/issue/ENG-0")]
    [InlineData("javascript:alert(1)")]
    [InlineData("")]
    public void Given_a_look_alike_url_When_classified_Then_it_is_an_ordinary_link(string url)
    {
        // Given
        // (the url)

        // When
        var chip = LinkChips.Classify(url);

        // Then
        Assert.Null(chip);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("https://github.com/o/r/pull/7", true)]
    [InlineData("github.com/o/r/pull/7", true)]
    [InlineData("#7", true)]
    [InlineData("PR #7", true)]
    [InlineData("#8", false)]
    [InlineData("the fix", false)]
    public void Given_a_label_When_checking_restated_Then_only_a_restatement_is_replaced(string label, bool restated)
    {
        // Given
        var chip = LinkChips.Classify("https://github.com/o/r/pull/7")!;

        // When
        var result = LinkChips.IsRestated(label, chip);

        // Then
        Assert.Equal(restated, result);
    }

    [Fact]
    public void Given_a_linear_identifier_label_When_checking_restated_Then_it_is_replaced()
    {
        // Given
        var chip = LinkChips.Classify("https://linear.app/acme/issue/ENG-5/x")!;

        // When
        var same = LinkChips.IsRestated("eng-5", chip);
        var other = LinkChips.IsRestated("#5", chip);

        // Then
        Assert.True(same);
        Assert.False(other);
    }

    [Fact]
    public void Given_a_bare_pr_url_in_a_reply_When_rendering_Then_it_is_a_chip_labelled_repo_number()
    {
        // Given
        var md = "See https://github.com/o/r/pull/7 and [the fix](https://github.com/o/r/pull/8) and https://linear.app/acme/issue/ENG-5/x.";

        // When
        var html = MarkdownRenderer.ToHtml(md);

        // Then
        Assert.Contains("class=\"ext-link link-chip\"", html.Replace("link-chip ext-link", "ext-link link-chip"));
        Assert.Contains(">o/r#7</a>", html);
        Assert.Contains("data-chip=\"pr\"", html);
        Assert.Contains("data-number=\"7\"", html);
        Assert.Contains(">the fix</a>", html);
        Assert.Contains(">ENG-5</a>", html);
        Assert.Contains("data-chip=\"linear\"", html);
        Assert.Contains("data-workspace=\"acme\"", html);
    }

    [Fact]
    public void Given_an_ordinary_link_When_rendering_Then_it_is_not_a_chip()
    {
        // Given
        var md = "[docs](https://example.com/o/r/pull/7)";

        // When
        var html = MarkdownRenderer.ToHtml(md);

        // Then
        Assert.DoesNotContain("link-chip", html);
    }

    [Fact]
    public void Given_a_pull_request_answer_When_parsed_Then_merged_and_draft_win_over_state()
    {
        // Given
        var merged = JsonNode.Parse("""{"title":"Fix","state":"closed","merged":true,"draft":false}""");
        var draft = JsonNode.Parse("""{"title":"WIP","state":"open","merged":false,"draft":true}""");
        var closed = JsonNode.Parse("""{"title":"No","state":"closed","merged":false,"draft":false}""");
        var open = JsonNode.Parse("""{"title":"Go","state":"open"}""");

        // When
        var states = new[] { merged, draft, closed, open }.Select(n => LinkPreview.FromPullRequest(n)?.State).ToArray();

        // Then
        Assert.Equal("merged,draft,closed,open", string.Join(',', states));
        Assert.Null(LinkPreview.FromPullRequest(JsonNode.Parse("""{"detail":"nope"}""")));
    }

    [Fact]
    public void Given_a_linear_answer_When_parsed_Then_the_team_state_name_is_used_else_the_type()
    {
        // Given
        var named = JsonNode.Parse("""{"title":"T","stateType":"started","stateName":"In Review"}""");
        var typed = JsonNode.Parse("""{"title":"T","stateType":"unstarted","stateName":""}""");
        var odd = JsonNode.Parse("""{"title":"T","stateType":"weird"}""");

        // When
        var a = LinkPreview.FromLinear(named);
        var b = LinkPreview.FromLinear(typed);

        // Then
        Assert.Equal(("started", "In Review"), (a!.State, a.Detail));
        Assert.Equal(("unstarted", "Todo"), (b!.State, b.Detail));
        Assert.Null(LinkPreview.FromLinear(odd));
    }

    [Fact]
    public async Task Given_two_chips_for_one_pr_When_previewing_Then_the_gateway_is_asked_once_with_the_desktop_route()
    {
        // Given
        var paths = new List<string>();
        var previews = new LinkPreviews((path, _, _) => { paths.Add(path); return Task.FromResult<JsonNode?>(JsonNode.Parse("""{"title":"Fix","state":"open"}""")); });
        var chip = LinkChips.Classify("https://github.com/o/r/pull/7")!;

        // When
        var first = await previews.GetAsync(chip, "default");
        var second = await previews.GetAsync(chip, "default");

        // Then
        Assert.Equal("open", first!.State);
        Assert.Same(first, second);
        Assert.Equal(["/api/git/github-pr?owner=o&repo=r&number=7"], paths);
    }

    [Fact]
    public async Task Given_a_linear_chip_When_previewing_Then_the_issue_route_is_used()
    {
        // Given
        var paths = new List<string>();
        var previews = new LinkPreviews((path, _, _) => { paths.Add(path); return Task.FromResult<JsonNode?>(JsonNode.Parse("""{"title":"T","stateType":"completed"}""")); });

        // When
        var preview = await previews.GetAsync(LinkChips.Classify("https://linear.app/acme/issue/ENG-5")!, null);

        // Then
        Assert.Equal("completed", preview!.State);
        Assert.Equal(["/api/linear/issue?workspace=acme&identifier=ENG-5"], paths);
    }

    [Fact]
    public async Task Given_a_github_issue_chip_When_previewing_Then_nothing_is_asked()
    {
        // Given
        var asked = 0;
        var previews = new LinkPreviews((_, _, _) => { asked++; return Task.FromResult<JsonNode?>(null); });

        // When
        var preview = await previews.GetAsync(LinkChips.Classify("https://github.com/o/r/issues/7")!, null);

        // Then
        Assert.Null(preview);
        Assert.Equal(0, asked);
    }

    [Fact]
    public async Task Given_a_failed_lookup_When_asked_again_Then_it_waits_a_minute_before_retrying()
    {
        // Given
        var now = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var calls = 0;
        var previews = new LinkPreviews((_, _, _) =>
        {
            calls++;
            if (calls == 1) throw new HttpRequestException("offline");
            return Task.FromResult<JsonNode?>(JsonNode.Parse("""{"title":"Fix","state":"open"}"""));
        }, () => now);
        var chip = LinkChips.Classify("https://github.com/o/r/pull/7")!;

        // When
        var failed = await previews.GetAsync(chip, null);
        var tooSoon = await previews.GetAsync(chip, null);
        now = now.AddSeconds(61);
        var retried = await previews.GetAsync(chip, null);

        // Then
        Assert.Null(failed);
        Assert.Null(tooSoon);
        Assert.Equal("open", retried!.State);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Given_the_same_pr_for_two_agents_When_previewing_Then_each_is_asked()
    {
        // Given
        var profiles = new List<string?>();
        var previews = new LinkPreviews((_, profile, _) => { profiles.Add(profile); return Task.FromResult<JsonNode?>(JsonNode.Parse("""{"title":"Fix","state":"open"}""")); });
        var chip = LinkChips.Classify("https://github.com/o/r/pull/7")!;

        // When
        await previews.GetAsync(chip, "a");
        await previews.GetAsync(chip, "b");

        // Then
        Assert.Equal("a,b", string.Join(',', profiles));
    }

    [Fact]
    public void Given_an_http_url_When_classified_Then_it_is_still_a_chip()
    {
        // Given
        var url = "http://github.com/o/r/pull/7";

        // When
        var chip = LinkChips.Classify(url);

        // Then
        Assert.NotNull(chip);
    }

    [Fact]
    public void Given_a_linear_chip_and_a_zero_label_When_checking_restated_Then_it_is_an_authored_label()
    {
        // Given
        var chip = LinkChips.Classify("https://linear.app/acme/issue/ENG-5")!;

        // When
        var restated = LinkChips.IsRestated("#0", chip);

        // Then
        Assert.False(restated);
    }

    [Fact]
    public void Given_a_merged_and_draft_answer_When_parsed_Then_merged_wins()
    {
        // Given
        var body = JsonNode.Parse("""{"title":"T","state":"open","merged":true,"draft":true}""");

        // When
        var preview = LinkPreview.FromPullRequest(body);

        // Then
        Assert.Equal("merged", preview!.State);
    }

    [Fact]
    public void Given_an_emphasised_label_that_restates_the_target_When_rendering_Then_the_authors_markup_stays()
    {
        // Given
        var md = "[**#7**](https://github.com/o/r/pull/7)";

        // When
        var html = MarkdownRenderer.ToHtml(md);

        // Then
        Assert.Contains("<strong>#7</strong>", html);
        Assert.Contains("link-chip", html);
    }

    [Fact]
    public void Given_an_encoded_dot_segment_as_repo_When_classified_Then_it_is_an_ordinary_link()
    {
        // Given
        var url = "https://github.com/o/%2e%2e/pull/7";

        // When
        var chip = LinkChips.Classify(url);

        // Then
        Assert.Null(chip);
    }
}
