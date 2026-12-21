using System.Net;
using Mercury.Core.Groups.Board;

namespace Mercury.Tests;

public class BoardProbeTests
{
    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string body) => new(code) { Content = new StringContent(body) };

    private static (HttpBoardProbe Probe, Stub Stub) Probe(Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        var stub = new Stub(answer);
        return (new HttpBoardProbe(new HttpClient(stub)), stub);
    }

    [Fact]
    public async Task Given_a_bot_users_token_When_who_is_asked_Then_it_reads_the_username_name_and_that_it_is_a_bot()
    {
        // Given
        var (probe, stub) = Probe(_ => Json(HttpStatusCode.OK, """{"id":9,"username":"bot-khost-win","name":"kHost win","bot_owner_id":3}"""));

        // When
        var who = await probe.WhoAsync("https://board.example/", "tok-1");

        // Then
        Assert.Equal(new BoardAccount(BoardProbeStatus.Ok, "bot-khost-win", "kHost win", true), who);
        Assert.Equal("https://board.example/api/v1/user", stub.Requests[0].RequestUri!.ToString());
        Assert.Equal("Bearer tok-1", stub.Requests[0].Headers.Authorization!.ToString());
    }

    [Theory]
    [InlineData("""{"username":"mduff","bot_owner_id":0}""")]
    [InlineData("""{"username":"mduff"}""")]
    [InlineData("""{"username":"mduff","name":"  "}""")]
    public async Task Given_a_normal_account_When_who_is_asked_Then_it_is_not_a_bot(string body)
    {
        var (probe, _) = Probe(_ => Json(HttpStatusCode.OK, body));
        var who = await probe.WhoAsync("https://board.example", "t");
        Assert.True(who.Ok);
        Assert.False(who.IsBot);
        Assert.Null(who.DisplayName);
    }

    [Fact]
    public async Task Given_a_working_token_without_the_user_permission_When_who_is_asked_Then_it_is_unreadable_not_rejected()
    {
        // Given
        var (probe, _) = Probe(r => r.RequestUri!.AbsolutePath == "/api/v1/token/test" ? Json(HttpStatusCode.OK, """{"message":"ok"}""") : Json(HttpStatusCode.Unauthorized, "{}"));

        // When
        var who = await probe.WhoAsync("https://board.example", "t");

        // Then
        Assert.Equal(BoardProbeStatus.Unreadable, who.Status);
    }

    [Fact]
    public async Task Given_a_refused_token_When_who_is_asked_Then_the_token_test_is_asked_before_calling_it_rejected()
    {
        // Given
        var (probe, stub) = Probe(_ => Json(HttpStatusCode.Unauthorized, "{}"));

        // When
        await probe.WhoAsync("https://board.example", "t");

        // Then
        Assert.Contains(stub.Requests, r => r.RequestUri!.AbsolutePath == "/api/v1/token/test");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Given_a_refused_token_When_who_is_asked_Then_it_is_rejected(HttpStatusCode code)
    {
        var (probe, _) = Probe(_ => Json(code, "{}"));
        var who = await probe.WhoAsync("https://board.example", "t");
        Assert.Equal(BoardProbeStatus.Rejected, who.Status);
        Assert.Equal($"HTTP {(int)code}", who.Error);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Given_other_http_errors_When_who_is_asked_Then_the_board_counts_as_unreachable_with_the_status(HttpStatusCode code)
    {
        var (probe, _) = Probe(_ => Json(code, "{}"));
        var who = await probe.WhoAsync("https://board.example", "t");
        Assert.Equal(BoardProbeStatus.Unreachable, who.Status);
        Assert.Equal($"the board answered HTTP {(int)code}", who.Error);
    }

    [Fact]
    public async Task Given_an_answer_that_is_not_a_user_When_who_is_asked_Then_the_board_counts_as_unreachable()
    {
        var (probe, _) = Probe(_ => Json(HttpStatusCode.OK, "<html>login</html>"));
        Assert.Equal(BoardProbeStatus.Unreachable, (await probe.WhoAsync("https://board.example", "t")).Status);
    }

    [Fact]
    public async Task Given_a_connection_that_fails_When_who_is_asked_Then_it_is_unreachable_with_the_reason()
    {
        var probe = new HttpBoardProbe(new HttpClient(new Stub(_ => throw new HttpRequestException("connection refused"))));
        var who = await probe.WhoAsync("https://board.example", "t");
        Assert.Equal(BoardProbeStatus.Unreachable, who.Status);
        Assert.Equal("connection refused", who.Error);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, ProjectAccess.Visible)]
    [InlineData(HttpStatusCode.Forbidden, ProjectAccess.Hidden)]
    [InlineData(HttpStatusCode.NotFound, ProjectAccess.Hidden)]
    [InlineData(HttpStatusCode.InternalServerError, ProjectAccess.Unknown)]
    [InlineData(HttpStatusCode.Unauthorized, ProjectAccess.Unknown)]
    public async Task Given_a_project_id_When_its_access_is_asked_Then_the_status_maps_to_visible_hidden_or_unknown(HttpStatusCode code, ProjectAccess expected)
    {
        var (probe, stub) = Probe(_ => Json(code, "{}"));
        Assert.Equal(expected, await probe.ProjectAsync("https://board.example/", "tok-1", "12"));
        Assert.Equal("https://board.example/api/v1/projects/12", stub.Requests[0].RequestUri!.ToString());
        Assert.Equal("Bearer tok-1", stub.Requests[0].Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task Given_a_connection_that_fails_When_project_access_is_asked_Then_it_is_unknown()
    {
        var probe = new HttpBoardProbe(new HttpClient(new Stub(_ => throw new HttpRequestException("down"))));
        Assert.Equal(ProjectAccess.Unknown, await probe.ProjectAsync("https://board.example", "t", "12"));
    }
}
