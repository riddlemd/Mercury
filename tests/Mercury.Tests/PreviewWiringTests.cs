using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.CommandCenter;
using Mercury.Core.Gateway;
using Mercury.Core.Shell;

namespace Mercury.Tests;

public class PreviewWiringTests
{
    private static GatewayEvent Event(string type, string payload, long seq) =>
        new(type, "s1", JsonNode.Parse(payload), new JsonObject { ["seq"] = seq, ["session_id"] = "s1", ["type"] = type });

    private static async Task<(FakeRpc Rpc, ChatSession Session)> Open(bool withCwd = false)
    {
        var rpc = new FakeRpc();
        var snapshot = FakeRpc.Snapshot();
        if (withCwd) snapshot["info"] = new JsonObject { ["cwd"] = "/work/app" };
        rpc.Answers["session.resume"] = _ => snapshot;
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null, "q", "a");
        var session = new ChatSession(rpc, "default", "s1", true);
        await session.OpenAsync();
        return (rpc, session);
    }

    [Fact]
    public async Task Given_an_open_chat_When_the_agent_sends_preview_open_Then_the_chat_raises_it_once_and_replays_are_ignored()
    {
        // Given
        var (_, session) = await Open();
        var raised = new List<GatewayEvent>();
        session.PreviewRequested += raised.Add;

        // When
        session.HandleEvent(Event("preview.open", "{\"url\":\"https://a.dev\"}", 11));
        session.HandleEvent(Event("preview.open", "{\"url\":\"https://a.dev\"}", 11));
        session.HandleEvent(Event("preview.open", "{\"url\":\"https://old.dev\"}", 5));
        session.HandleEvent(Event("preview.close", "{\"url\":\"https://a.dev\"}", 12));

        // Then
        Assert.Equal(["preview.open", "preview.close"], raised.Select(e => e.Type));
    }

    [Fact]
    public async Task Given_an_event_for_another_kind_of_thing_When_it_arrives_Then_no_preview_request_is_raised()
    {
        // Given
        var (_, session) = await Open();
        var raised = 0;
        session.PreviewRequested += _ => raised++;

        // When
        session.HandleEvent(Event("message.delta", "{\"text\":\"hi\"}", 11));

        // Then
        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task Given_a_request_that_arrives_before_the_transcript_is_attached_When_the_chat_opens_Then_it_is_raised_after_attach()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null, "q", "a");
        rpc.Gates["session.resume"] = new TaskCompletionSource();
        var session = new ChatSession(rpc, "default", "s1", true);
        var raised = new List<GatewayEvent>();
        session.PreviewRequested += raised.Add;
        var open = session.OpenAsync();
        session.HandleEvent(Event("preview.open", "{\"url\":\"https://a.dev\"}", 11));
        var early = raised.Count;

        // When
        rpc.Gates["session.resume"].SetResult();
        await open;

        // Then
        Assert.Equal(0, early);
        Assert.Single(raised);
    }

    [Fact]
    public async Task Given_a_chat_whose_info_names_its_folder_When_opened_Then_the_folder_is_known_and_a_later_info_without_one_keeps_it()
    {
        // Given
        var (_, session) = await Open(withCwd: true);
        var known = session.Cwd;

        // When
        session.HandleEvent(Event("session.info", "{\"model\":\"m\"}", 11));

        // Then
        Assert.Equal("/work/app", known);
        Assert.Equal("/work/app", session.Cwd);
    }

    [Fact]
    public async Task Given_a_chat_without_a_reported_folder_When_asked_Then_it_has_none()
    {
        // Given / When
        var (_, session) = await Open();

        // Then
        Assert.Null(session.Cwd);
    }

    [Fact]
    public void Given_the_preview_pane_is_shown_or_not_When_listing_actions_Then_the_toggle_says_hide_or_show()
    {
        // Given
        var shown = PaletteCatalog.Build(new PaletteSnapshot([], false, false, true, PreviewPaneShown: true));
        var hidden = PaletteCatalog.Build(new PaletteSnapshot([], false, false, true));

        // When / Then
        Assert.Equal("Hide preview pane", shown.Single(i => i.Action == PaletteAction.TogglePreviewPane).Title);
        Assert.Equal("Show preview pane", hidden.Single(i => i.Action == PaletteAction.TogglePreviewPane).Title);
    }

    [Fact]
    public void Given_the_word_preview_typed_When_searching_Then_the_pane_toggle_is_an_action_hit()
    {
        // Given
        var items = PaletteCatalog.Build(new PaletteSnapshot([], false, false, true));

        // When
        var sections = PaletteCatalog.Rank(items, FuzzyQuery.Parse("preview"));

        // Then
        Assert.Contains(sections.SelectMany(s => s.Items), i => i.Action == PaletteAction.TogglePreviewPane);
    }

    [Fact]
    public void Given_a_layout_with_a_preview_width_When_saved_and_loaded_Then_the_width_and_fold_come_back()
    {
        // Given
        var path = Path.Combine(Path.GetTempPath(), $"mercury-layout-{Guid.NewGuid():N}.json");
        var store = new ShellLayoutStore(path);

        // When
        store.Update(l => l with { PreviewWidth = 612, PreviewCollapsed = false });
        var reloaded = new ShellLayoutStore(path).Layout;

        // Then
        Assert.Equal(612, reloaded.PreviewWidth);
        Assert.False(reloaded.PreviewCollapsed);
    }

    [Fact]
    public void Given_a_layout_saved_before_the_pane_existed_When_loaded_Then_the_pane_is_folded_at_its_default_width()
    {
        // Given
        var path = Path.Combine(Path.GetTempPath(), $"mercury-layout-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, "{\"ChatsWidth\":300}");

        // When
        var layout = new ShellLayoutStore(path).Layout;

        // Then
        Assert.True(layout.PreviewCollapsed);
        Assert.Equal(Mercury.Core.Preview.PreviewPaneState.DefaultWidth, layout.PreviewWidth);
    }
}
