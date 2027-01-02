using System.Text.Json.Nodes;
using Mercury.Core.CommandCenter;
using Mercury.Core.Sessions;

namespace Mercury.Tests;

/// <summary>Runs an agent starts on its own (one-shot, tool, kanban and editor sessions) listed in their own source groups,
/// so the person sees everything agents do. A deliberate difference from Hermes desktop, which lists none of them.</summary>
public class AgentRunSourcesTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(20000);

    private static JsonObject SidebarRow(string id, string source, int minutesAgo = 0) => new()
    {
        ["id"] = id, ["source"] = source, ["title"] = id, ["last_active"] = Now.AddMinutes(-minutesAgo).ToUnixTimeSeconds(), ["message_count"] = 3,
    };

    private static SessionRow Row(string id, string source, int minutesAgo = 0) =>
        new("default", id, id, null, source, Now.AddMinutes(-minutesAgo), 3, false, false);

    private static Dictionary<string, string> Args(string query) =>
        query[(query.IndexOf('?') + 1)..].Split('&').Select(a => a.Split('=', 2)).ToDictionary(a => a[0], a => a[1]);

    [Fact]
    public void Given_the_sidebar_query_When_built_Then_the_messaging_slice_names_the_run_sources_and_no_longer_excludes_them()
    {
        // Given
        var profile = "work";

        // When
        var args = Args(GatewaySessionSource.SidebarQuery(profile, 20));

        // Then
        var exclude = args["messaging_exclude"].Split(',');
        var sources = args["messaging_sources"].Split(',');
        foreach (var run in new[] { "oneshot", "tool", "kanban", "acp" })
        {
            Assert.DoesNotContain(run, exclude);
            Assert.Contains(run, sources);
        }
        Assert.Contains("cron", exclude);
        Assert.Contains("desktop", exclude);
        Assert.Contains("matrix", sources);
        Assert.Contains("webhook", sources);
        Assert.DoesNotContain("subagent", sources);
        Assert.Equal("acp,cron,kanban,oneshot,subagent,tool", string.Join(',', args["recents_exclude"].Split(',').Take(6)));
    }

    [Fact]
    public void Given_a_sidebar_answer_with_run_rows_in_the_messaging_slice_When_parsed_Then_they_are_sourced_not_own_chats()
    {
        // Given
        var body = new JsonObject
        {
            ["recents"] = new JsonObject { ["sessions"] = new JsonArray(SidebarRow("own", "desktop")) },
            ["messaging"] = new JsonObject
            {
                ["sessions"] = new JsonArray(SidebarRow("o1", "oneshot"), SidebarRow("t1", "tool"), SidebarRow("k1", "kanban"), SidebarRow("a1", "acp"), SidebarRow("x1", "unknown-thing")),
            },
        };

        // When
        var page = GatewaySessionSource.ParseSidebar(body, "default");

        // Then
        Assert.Equal(["own"], page.Rows.Select(r => r.Id));
        Assert.Equal(["o1", "t1", "k1", "a1"], page.Sourced.Select(r => r.Id));
    }

    [Fact]
    public void Given_an_older_gateway_with_no_run_rows_in_its_answer_When_parsed_Then_the_groups_are_simply_empty()
    {
        // Given: an older Hermes ignores messaging_sources and its messaging slice holds platforms only.
        var body = new JsonObject
        {
            ["recents"] = new JsonObject { ["sessions"] = new JsonArray(SidebarRow("own", "desktop")) },
            ["messaging"] = new JsonObject { ["sessions"] = new JsonArray(SidebarRow("mx", "matrix")) },
        };

        // When
        var page = GatewaySessionSource.ParseSidebar(body, "default");

        // Then
        Assert.Equal(["matrix"], ChatSources.Groups(page.Sourced).Select(g => g.Id));
    }

    [Fact]
    public void Given_subagent_rows_the_recents_slice_lists_When_parsed_Then_they_go_in_a_group_not_among_the_own_chats()
    {
        // Given: with sessions.show_subagents on, Hermes lifts the subagent exclusion and the runs come back as recents.
        var body = new JsonObject
        {
            ["recents"] = new JsonObject { ["sessions"] = new JsonArray(SidebarRow("own", "desktop"), SidebarRow("s1", "subagent")) },
        };

        // When
        var page = GatewaySessionSource.ParseSidebar(body, "default");

        // Then
        Assert.Equal(["own"], page.Rows.Select(r => r.Id));
        Assert.Equal("subagent", ChatSources.Groups(page.Sourced).Single().Id);
    }

    [Fact]
    public void Given_rows_from_every_source_When_grouped_Then_platforms_come_first_then_webhooks_the_run_groups_in_a_fixed_order_and_automations_last()
    {
        // Given
        var rows = new[]
        {
            Row("cron1", "cron", 0), Row("s1", "subagent", 0), Row("a1", "acp", 0), Row("k1", "kanban", 0), Row("t1", "tool", 0), Row("o1", "oneshot", 900),
            Row("hook1", "webhook", 0), Row("mx1", "matrix", 500), Row("own", "desktop", 0),
        };

        // When
        var groups = ChatSources.Groups(rows);

        // Then
        Assert.Equal(["matrix", ChatSources.Webhooks, "oneshot", "tool", "kanban", "acp", "subagent", ChatSources.Automations], groups.Select(g => g.Id));
        Assert.Equal(["Matrix", "Webhooks", "One-shot", "Tool runs", "Kanban", "Editors", "Subagents", "Automations"], groups.Select(g => g.Label));
    }

    [Theory]
    [InlineData("oneshot", "One-shot")]
    [InlineData("tool", "Tool runs")]
    [InlineData("kanban", "Kanban")]
    [InlineData("acp", "Editors")]
    [InlineData("subagent", "Subagents")]
    [InlineData("telegram", "Telegram")]
    public void Given_a_source_When_its_group_is_named_Then_it_reads_in_plain_words(string source, string label)
    {
        // Given / When
        var name = ChatSources.GroupLabel(source);

        // Then
        Assert.Equal(label, name);
    }

    [Theory]
    [InlineData("oneshot")]
    [InlineData("tool")]
    [InlineData("kanban")]
    [InlineData("acp")]
    [InlineData("subagent")]
    public void Given_a_run_source_When_asked_about_sending_Then_no_messaging_platform_guards_its_composer(string source)
    {
        // Given / When
        var platform = ChatSources.MessagingPlatform(source);

        // Then: like Automations rows, a run opens its transcript and takes a message, since nothing goes out to a room.
        Assert.Null(platform);
        Assert.NotNull(ChatSources.GroupOf(source));
    }

    [Fact]
    public void Given_the_content_search_When_its_exclusion_is_read_Then_only_child_sessions_stay_out()
    {
        // Given / When
        var exclude = ChatSources.SearchExclude;

        // Then
        Assert.Equal("subagent", exclude);
    }

    [Fact]
    public void Given_a_full_messaging_slice_of_runs_When_counted_Then_the_group_reads_as_capped()
    {
        // Given
        var state = new ProfileSessions(new ProfileInfo("default", "/h", "Default", "#fff", true, false), [], System.Collections.Immutable.ImmutableDictionary<string, SessionStatus>.Empty, 20, false, null, true, null)
        {
            Sourced = [Row("o1", "oneshot"), Row("o2", "oneshot")], MessagingCapped = true,
        };

        // When
        var count = state.GroupCount(ChatSources.Groups(state.Sourced).Single());

        // Then
        Assert.Equal("2+", count);
    }

    [Fact]
    public void Given_runs_among_the_palette_chats_When_nothing_is_typed_Then_recents_leave_the_runs_out_as_they_do_automations()
    {
        // Given
        var own = new PaletteItem("c1", PaletteKind.Chat, "Mine") { LastActive = Now };
        var run = new PaletteItem("c2", PaletteKind.Chat, "Run") { LastActive = Now, Source = "oneshot" };

        // When
        var sections = PaletteCatalog.Recents([own, run]);

        // Then
        Assert.Equal(["c1"], sections.Single(s => s.Heading == "Recent chats").Items.Select(i => i.Id));
    }
}
