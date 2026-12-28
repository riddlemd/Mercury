using System.Text.Json.Nodes;
using Mercury.Core.Agents;
using Mercury.Core.Chat;
using Mercury.Core.ChatItems;
using Mercury.Core.Gateway;
using Mercury.Core.Library;

namespace Mercury.Tests;

public class LibraryReadTests
{
    private sealed class FakeSource : ILibrarySource
    {
        public Dictionary<string, List<LibrarySession>> Sessions { get; } = [];
        public Dictionary<string, string> Text { get; } = [];
        public HashSet<string> BrokenProfiles { get; } = [];
        public HashSet<string> BrokenChats { get; } = [];
        public List<string> Read { get; } = [];
        public int Limit { get; private set; }
        private int _running, _peak;
        public int Peak => _peak;

        public Task<IReadOnlyList<LibrarySession>> RecentAsync(string profile, int limit, CancellationToken ct)
        {
            Limit = limit;
            if (BrokenProfiles.Contains(profile)) throw new HttpRequestException("down");
            return Task.FromResult<IReadOnlyList<LibrarySession>>(Sessions.GetValueOrDefault(profile) ?? []);
        }

        public async Task<IReadOnlyList<ChatMessage>> MessagesAsync(string profile, string sessionId, CancellationToken ct)
        {
            var now = Interlocked.Increment(ref _running);
            int seen;
            do { seen = _peak; } while (now > seen && Interlocked.CompareExchange(ref _peak, now, seen) != seen);
            try
            {
                await Task.Delay(15, ct);
                lock (Read) Read.Add(profile + "/" + sessionId);
                if (BrokenChats.Contains(sessionId)) throw new HttpRequestException("gone");
                var message = new ChatMessage { Id = sessionId, Role = ChatRole.Assistant, Timestamp = new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero) };
                message.Parts.Add(new TextPart { Text = Text.GetValueOrDefault(sessionId) ?? "nothing here" });
                return [message];
            }
            finally { Interlocked.Decrement(ref _running); }
        }
    }

    private static LibrarySession Row(string id, double active, int count = 5) => new(id, "Chat " + id, active, count);

    [Fact]
    public async Task Given_a_machine_with_two_agents_When_refreshing_Then_the_sixty_newest_chats_across_them_are_read()
    {
        // Given
        var source = new FakeSource();
        source.Sessions["coder"] = [.. Enumerable.Range(0, 40).Select(i => Row($"c{i}", 1000 + i * 2))];
        source.Sessions["writer"] = [.. Enumerable.Range(0, 40).Select(i => Row($"w{i}", 1001 + i * 2))];
        var index = new LibraryIndex();

        // When
        var result = await LibraryReader.RefreshAsync("studio", ["coder", "writer"], source, index, null, null, CancellationToken.None);

        // Then
        Assert.Equal(60, result.Read);
        Assert.Equal(60, index.ChatCount);
        Assert.Equal(LibraryIndex.MaxChats, source.Limit);
        Assert.DoesNotContain("coder/c0", source.Read);
        Assert.Contains("writer/w39", source.Read);
    }

    [Fact]
    public async Task Given_many_chats_When_refreshing_Then_at_most_four_are_read_at_once()
    {
        // Given
        var source = new FakeSource();
        source.Sessions["coder"] = [.. Enumerable.Range(0, 20).Select(i => Row($"c{i}", 1000 + i))];

        // When
        await LibraryReader.RefreshAsync("studio", ["coder"], source, new LibraryIndex(), null, null, CancellationToken.None);

        // Then
        Assert.Equal(LibraryReader.Concurrency, source.Peak);
        Assert.Equal(4, LibraryReader.Concurrency);
    }

    [Fact]
    public async Task Given_a_refresh_before_When_refreshing_again_Then_only_chats_whose_marker_moved_are_read()
    {
        // Given
        var source = new FakeSource();
        source.Sessions["coder"] = [Row("a", 10), Row("b", 20), Row("c", 30)];
        var index = new LibraryIndex();
        await LibraryReader.RefreshAsync("studio", ["coder"], source, index, null, null, CancellationToken.None);
        source.Read.Clear();
        source.Sessions["coder"] = [Row("a", 10), Row("b", 21), Row("c", 30, count: 7)];

        // When
        var result = await LibraryReader.RefreshAsync("studio", ["coder"], source, index, null, null, CancellationToken.None);

        // Then
        Assert.Equal(2, result.Read);
        Assert.Equal(["coder/b", "coder/c"], source.Read.Order());
    }

    [Fact]
    public async Task Given_a_chat_that_no_longer_lists_When_refreshing_Then_its_items_leave_the_library()
    {
        // Given
        var source = new FakeSource();
        source.Sessions["coder"] = [Row("a", 10), Row("b", 20)];
        source.Text["a"] = "MEDIA:/home/sam/out/a.png";
        source.Text["b"] = "MEDIA:/home/sam/out/b.png";
        var index = new LibraryIndex();
        await LibraryReader.RefreshAsync("studio", ["coder"], source, index, null, null, CancellationToken.None);
        source.Sessions["coder"] = [Row("a", 10)];

        // When
        await LibraryReader.RefreshAsync("studio", ["coder"], source, index, null, null, CancellationToken.None);

        // Then
        Assert.Equal(["/home/sam/out/a.png"], index.Items().Select(i => i.Value));
    }

    [Fact]
    public async Task Given_one_agent_that_fails_to_list_When_refreshing_Then_the_others_read_and_its_old_items_stay()
    {
        // Given
        var source = new FakeSource();
        source.Sessions["coder"] = [Row("a", 10)];
        source.Sessions["writer"] = [Row("w", 11)];
        source.Text["a"] = "MEDIA:/home/sam/out/a.png";
        var index = new LibraryIndex();
        await LibraryReader.RefreshAsync("studio", ["coder", "writer"], source, index, null, null, CancellationToken.None);
        source.BrokenProfiles.Add("coder");
        source.Sessions["writer"] = [Row("w", 12)];

        // When
        var result = await LibraryReader.RefreshAsync("studio", ["coder", "writer"], source, index, null, null, CancellationToken.None);

        // Then
        Assert.Equal(["coder"], result.FailedProfiles);
        Assert.Equal(1, result.Read);
        Assert.Equal(["/home/sam/out/a.png"], index.Items().Select(i => i.Value));
    }

    [Fact]
    public async Task Given_every_agent_fails_to_list_When_refreshing_Then_the_result_says_so_and_nothing_is_dropped()
    {
        // Given
        var source = new FakeSource();
        source.Sessions["coder"] = [Row("a", 10)];
        source.Text["a"] = "MEDIA:/home/sam/out/a.png";
        var index = new LibraryIndex();
        await LibraryReader.RefreshAsync("studio", ["coder"], source, index, null, null, CancellationToken.None);
        source.BrokenProfiles.Add("coder");

        // When
        var result = await LibraryReader.RefreshAsync("studio", ["coder"], source, index, null, null, CancellationToken.None);

        // Then
        Assert.True(result.ListingFailed);
        Assert.Equal(1, index.ChatCount);
    }

    [Fact]
    public async Task Given_a_chat_that_left_the_list_and_nothing_new_When_refreshing_Then_the_page_is_told_once()
    {
        // Given
        var source = new FakeSource();
        source.Sessions["coder"] = [Row("a", 10), Row("b", 20)];
        var index = new LibraryIndex();
        await LibraryReader.RefreshAsync("studio", ["coder"], source, index, null, null, CancellationToken.None);
        source.Sessions["coder"] = [Row("a", 10)];
        var changes = 0;

        // When
        await LibraryReader.RefreshAsync("studio", ["coder"], source, index, null, () => changes++, CancellationToken.None);

        // Then
        Assert.Equal(1, changes);
    }

    [Fact]
    public async Task Given_an_agent_roster_that_is_empty_When_refreshing_Then_nothing_is_read_or_forgotten()
    {
        // Given
        var source = new FakeSource();
        source.Sessions["coder"] = [Row("a", 10)];
        var index = new LibraryIndex();
        await LibraryReader.RefreshAsync("studio", ["coder"], source, index, null, null, CancellationToken.None);

        // When
        var result = await LibraryReader.RefreshAsync("studio", [], source, index, null, null, CancellationToken.None);

        // Then
        Assert.Equal(0, result.Read);
        Assert.False(result.ListingFailed);
        Assert.Equal(1, index.ChatCount);
    }

    [Fact]
    public async Task Given_a_chat_that_cannot_be_read_When_refreshing_Then_it_is_reported_and_tried_again_next_time()
    {
        // Given
        var source = new FakeSource();
        source.Sessions["coder"] = [Row("ok", 10), Row("bad", 20)];
        source.BrokenChats.Add("bad");
        var index = new LibraryIndex();

        // When
        var result = await LibraryReader.RefreshAsync("studio", ["coder"], source, index, null, null, CancellationToken.None);
        source.BrokenChats.Clear();
        source.Read.Clear();
        await LibraryReader.RefreshAsync("studio", ["coder"], source, index, null, null, CancellationToken.None);

        // Then
        Assert.Equal(["bad"], result.FailedChats.Select(c => c.Key.SessionId));
        Assert.Equal(1, result.Read);
        Assert.Equal(["coder/bad"], source.Read);
    }

    [Fact]
    public async Task Given_a_refresh_When_chats_finish_Then_progress_counts_up_and_changes_fire_per_chat()
    {
        // Given
        var source = new FakeSource();
        source.Sessions["coder"] = [Row("a", 10), Row("b", 20), Row("c", 30)];
        var progress = new List<LibraryProgress>();
        var changes = 0;

        // When
        await LibraryReader.RefreshAsync("studio", ["coder"], source, new LibraryIndex(), p => { lock (progress) progress.Add(p); }, () => Interlocked.Increment(ref changes), CancellationToken.None);

        // Then
        Assert.Equal(new LibraryProgress(0, 3), progress[0]);
        Assert.Equal(new LibraryProgress(3, 3), progress[^1]);
        Assert.Equal(3, changes);
    }

    [Fact]
    public async Task Given_chats_with_files_When_refreshing_Then_items_carry_their_chat_title_and_machine()
    {
        // Given
        var source = new FakeSource();
        source.Sessions["coder"] = [new LibrarySession("a", "Plan the launch", 50, 3)];
        source.Text["a"] = "Saved MEDIA:/home/sam/out/plan.pdf and see https://example.com/launch/checklist";
        var index = new LibraryIndex();

        // When
        await LibraryReader.RefreshAsync("studio", ["coder"], source, index, null, null, CancellationToken.None);

        // Then
        Assert.All(index.Items(), i => { Assert.Equal("Plan the launch", i.ChatTitle); Assert.Equal(new LibraryChatKey("studio", "coder", "a"), i.Chat); });
        Assert.Contains(index.Items(), i => i.Kind == LibraryKind.File && i.Value == "/home/sam/out/plan.pdf");
        Assert.Contains(index.Items(), i => i.Kind == LibraryKind.Link);
    }

    [Fact]
    public async Task Given_a_chat_whose_rows_have_no_time_When_refreshing_Then_the_chats_last_activity_stands_in()
    {
        // Given
        var source = new UntimedSource();
        var index = new LibraryIndex();

        // When
        await LibraryReader.RefreshAsync("studio", ["coder"], source, index, null, null, CancellationToken.None);

        // Then
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), Assert.Single(index.Items()).Time);
    }

    private sealed class UntimedSource : ILibrarySource
    {
        public Task<IReadOnlyList<LibrarySession>> RecentAsync(string profile, int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<LibrarySession>>([new LibrarySession("u", "Untimed", 1_700_000_000, 2)]);

        public Task<IReadOnlyList<ChatMessage>> MessagesAsync(string profile, string sessionId, CancellationToken ct)
        {
            var message = new ChatMessage { Id = "u", Role = ChatRole.Assistant };
            message.Parts.Add(new TextPart { Text = "MEDIA:/home/sam/out/untimed.png" });
            return Task.FromResult<IReadOnlyList<ChatMessage>>([message]);
        }
    }

    // ----- the Hermes REST shapes -----

    [Fact]
    public void Given_a_sessions_page_When_parsing_Then_rows_carry_id_title_activity_and_count()
    {
        // Given
        var body = JsonNode.Parse("""
            {"sessions":[
              {"id":"s1","title":"Plan","last_active":1700000100.5,"message_count":8},
              {"id":"s2","title":null,"preview":"hello there","started_at":1700000000,"message_count":2},
              {"id":"","title":"no id"},
              {"id":"s3"},
              {"id":"s4","title":"   ","preview":"from the preview"}
            ]}
            """);

        // When
        var rows = LibrarySessions.Parse(body);

        // Then
        Assert.Equal(["s1", "s2", "s3", "s4"], rows.Select(r => r.Id));
        Assert.Equal("from the preview", rows[3].Title);
        Assert.Equal(new LibrarySession("s1", "Plan", 1700000100.5, 8), rows[0]);
        Assert.Equal("hello there", rows[1].Title);
        Assert.Equal(1700000000, rows[1].LastActive);
        Assert.Equal("Untitled chat", rows[2].Title);
        Assert.Equal(0, rows[2].MessageCount);
    }

    [Fact]
    public void Given_a_bare_array_When_parsing_sessions_Then_it_reads_like_the_wrapped_form()
    {
        // Given / When
        var rows = LibrarySessions.Parse(JsonNode.Parse("""[{"id":"s1","title":"T","last_active":5,"message_count":1}]"""));

        // Then
        Assert.Equal("s1", Assert.Single(rows).Id);
    }

    [Fact]
    public void Given_stored_rows_When_building_Then_assistant_text_and_tool_results_become_messages_and_the_rest_is_dropped()
    {
        // Given
        var rows = JsonNode.Parse("""
            [
              {"role":"user","content":"make a chart MEDIA:/home/sam/from-user.png","timestamp":1700000000},
              {"role":"assistant","content":"Here: MEDIA:/home/sam/out/chart.png","timestamp":1700000010.5},
              {"role":"assistant","content":null,"tool_calls":[{"id":"t1"}],"timestamp":1700000011},
              {"role":"tool","tool_name":"write_file","tool_call_id":"t1","content":"{\"path\":\"/home/sam/out/data.csv\"}","timestamp":1700000012},
              {"role":"system","content":"scaffold"},
              {"role":"assistant","content":"   "},
              {"role":"assistant","content":"hidden note","display_kind":"hidden"}
            ]
            """)!.AsArray();

        // When
        var messages = RestTranscript.Build(rows);

        // Then
        Assert.Equal(2, messages.Count);
        Assert.All(messages, m => Assert.Equal(ChatRole.Assistant, m.Role));
        Assert.Equal("Here: MEDIA:/home/sam/out/chart.png", Assert.IsType<TextPart>(messages[0].Parts[0]).Text);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1700000010500), messages[0].Timestamp);
        var tool = Assert.IsType<ToolPart>(messages[1].Parts[0]);
        Assert.Equal("write_file", tool.Name);
        Assert.Equal("t1", tool.ToolId);
        Assert.Contains("data.csv", tool.Result);
    }

    [Fact]
    public void Given_a_tool_row_whose_content_is_an_object_When_building_Then_its_json_is_the_result()
    {
        // Given
        var rows = JsonNode.Parse("""[{"role":"tool","name":"terminal","content":{"output":"ok"}}]""")!.AsArray();

        // When
        var messages = RestTranscript.Build(rows);

        // Then
        var tool = Assert.IsType<ToolPart>(Assert.Single(messages).Parts[0]);
        Assert.Equal("terminal", tool.Name);
        Assert.Equal("""{"output":"ok"}""", tool.Result);
        Assert.StartsWith("tool-", tool.ToolId);
    }

    [Fact]
    public void Given_stored_rows_When_scanning_them_Then_the_snapshot_finds_the_files_and_links_the_agent_made()
    {
        // Given
        var rows = JsonNode.Parse("""
            [
              {"role":"assistant","content":"Done. MEDIA:/home/sam/out/chart.png and https://example.com/docs/guide","timestamp":1700000010},
              {"role":"tool","tool_name":"write_file","content":"{\"path\":\"/home/sam/out/data.csv\"}","timestamp":1700000012}
            ]
            """)!.AsArray();

        // When
        var snapshot = ChatItemsSnapshot.From(RestTranscript.Build(rows), DateTimeOffset.UnixEpoch);

        // Then
        Assert.Contains(snapshot.Files, f => f.Value == "/home/sam/out/chart.png");
        Assert.Contains(snapshot.Files, f => f.Value == "/home/sam/out/data.csv");
        Assert.Single(snapshot.Links);
    }

    private sealed class RecordingRest : IRestClient
    {
        public List<string> Paths { get; } = [];
        public Func<string, JsonNode?> Answer { get; set; } = _ => null;

        public Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default)
        {
            Paths.Add(path);
            return Task.FromResult(new RestResponse(Answer(path), null, false));
        }

        public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default) => Task.FromResult<JsonNode?>(null);

        public void Dispose() { }
    }

    [Fact]
    public async Task Given_an_agent_When_listing_recent_chats_Then_it_asks_for_the_newest_with_messages_in_that_profile()
    {
        // Given
        var rest = new RecordingRest { Answer = _ => JsonNode.Parse("""{"sessions":[{"id":"s1","title":"T","last_active":9,"message_count":2}]}""") };
        var client = new AgentsClient(rest, null!, false);

        // When
        var rows = await client.RecentChatsAsync("my coder", 60);

        // Then
        Assert.Equal("/api/sessions?limit=60&offset=0&min_messages=1&archived=exclude&order=recent&profile=my%20coder", Assert.Single(rest.Paths));
        Assert.Equal("s1", Assert.Single(rows).Id);
    }

    [Fact]
    public async Task Given_a_long_chat_When_reading_its_messages_Then_pages_of_five_hundred_are_followed_to_the_end()
    {
        // Given
        var rest = new RecordingRest
        {
            Answer = path =>
            {
                var offset = path.Contains("offset=500") ? 500 : 0;
                var rows = new JsonArray();
                for (var i = 0; i < (offset == 0 ? 500 : 3); i++) rows.Add(new JsonObject { ["role"] = "assistant", ["content"] = $"row {offset + i}" });
                return new JsonObject { ["messages"] = rows };
            },
        };
        var client = new AgentsClient(rest, null!, false);

        // When
        var messages = await client.ChatMessagesAsync("coder", "s 1");

        // Then
        Assert.Equal(503, messages.Count);
        Assert.Equal(
            ["/api/sessions/s%201/messages?limit=500&offset=0&order=oldest&include_compacted=true&profile=coder",
             "/api/sessions/s%201/messages?limit=500&offset=500&order=oldest&include_compacted=true&profile=coder"],
            rest.Paths);
    }

    [Fact]
    public async Task Given_a_chat_that_never_ends_When_reading_its_messages_Then_the_read_stops_at_the_page_cap()
    {
        // Given
        var rest = new RecordingRest
        {
            Answer = _ =>
            {
                var rows = new JsonArray();
                for (var i = 0; i < 500; i++) rows.Add(new JsonObject { ["role"] = "assistant", ["content"] = "x" });
                return new JsonObject { ["messages"] = rows };
            },
        };
        var client = new AgentsClient(rest, null!, false);

        // When
        await client.ChatMessagesAsync("coder", "s");

        // Then
        Assert.Equal(20, rest.Paths.Count);
        Assert.Equal(20, AgentsClient.MaxMessagePages);
    }
}
