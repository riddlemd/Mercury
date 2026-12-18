using System.Text.Json.Nodes;
using Mercury.Core.Chat;

namespace Mercury.Tests;

public class UrlAttachTests
{
    private static async Task<(FakeRpc Rpc, ChatSession Session)> OpenAsync()
    {
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = _ => new JsonObject { ["rows"] = new JsonArray() };
        rpc.Answers["prompt.submit"] = _ => new JsonObject { ["status"] = "started" };
        var session = new ChatSession(rpc, "default", "s1", true);
        await session.OpenAsync();
        return (rpc, session);
    }

    [Theory]
    [InlineData("  https://example.com/post  ", "@url:https://example.com/post")]
    [InlineData("HTTP://example.com/a b", "@url:`HTTP://example.com/a b`")]
    [InlineData("https://example.com/(x)", "@url:`https://example.com/(x)`")]
    public void Given_a_full_link_When_added_Then_it_becomes_a_link_chip_whose_ref_leads_the_text(string typed, string refText)
    {
        // Given / When
        var chip = Attachments.FromUrl(typed)!;

        // Then
        Assert.Equal((AttachmentKind.Url, typed.Trim(), refText), (chip.Kind, chip.Name, chip.RefText));
        Assert.False(chip.IsMedia);
    }

    [Theory]
    [InlineData("example.com")]
    [InlineData("ftp://example.com")]
    [InlineData("   ")]
    [InlineData("see https://example.com")]
    public void Given_anything_but_a_full_http_link_When_added_Then_nothing_is_made(string typed)
    {
        // Given / When / Then
        Assert.Null(Attachments.FromUrl(typed));
        Assert.False(ComposerRefs.LooksLikeUrl(typed));
    }

    [Fact]
    public void Given_a_link_typed_with_spaces_around_When_checked_Then_it_still_looks_like_a_link()
    {
        // Given / When / Then
        Assert.True(ComposerRefs.LooksLikeUrl("  https://example.com  "));
    }

    [Fact]
    public async Task Given_a_link_chip_and_typed_text_When_sent_Then_the_ref_leads_the_text_and_nothing_is_uploaded()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.AddAttachment(Attachments.FromUrl("https://example.com/post")!);

        // When
        await session.SendAsync("summarise this");

        // Then
        Assert.Equal("@url:https://example.com/post\n\nsummarise this", rpc.Last("prompt.submit")["text"]!.GetValue<string>());
        Assert.DoesNotContain(rpc.Calls, c => c.Method is "file.attach" or "image.attach_bytes");
        Assert.Null(rpc.Last("prompt.submit")["attachments"]);
        Assert.Empty(session.DraftAttachments);
    }

    [Fact]
    public async Task Given_the_same_link_added_twice_When_sent_Then_it_goes_once()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.AddAttachment(Attachments.FromUrl("https://example.com")!);
        session.AddAttachment(Attachments.FromUrl(" https://example.com ")!);

        // When
        await session.SendAsync("");

        // Then
        Assert.Equal("@url:https://example.com", rpc.Last("prompt.submit")["text"]!.GetValue<string>());
    }

    [Fact]
    public void Given_a_stored_turn_with_a_link_ref_When_split_Then_the_link_is_a_chip_and_the_prose_is_kept()
    {
        // Given / When
        var (text, attachments) = Attachments.Split("@url:`https://example.com/a b`\n\nsummarise this");

        // Then
        Assert.Equal("summarise this", text);
        Assert.Equal([new MessageAttachment(AttachmentKind.Url, "https://example.com/a b", "https://example.com/a b")], attachments);
    }
}
