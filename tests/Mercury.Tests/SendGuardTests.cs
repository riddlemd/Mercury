using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;
using Mercury.Core.Sessions;
using Mercury.Core.Tabs;

namespace Mercury.Tests;

/// <summary>
/// A send must only reach the session it belongs to: a new chat's own creation, never a messaging room's session.
/// Covers the reported send into a Matrix-origin session from Mercury and the three hypotheses for how it happened.
/// </summary>
public class SendGuardTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(20000);

    private static SessionRow MatrixRow(string id = "20260101_000000_mx", string gateway = GatewayRegistry.LocalId) =>
        new("default", id, "Room thread", "[bot1] hi", "matrix", Now, 4, false, false)
        {
            Gateway = gateway, Origin = new ChatOrigin("Agents", "group", "bot1", true), Model = "claude-x",
        };

    private static FakeRpc Rpc()
    {
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = p => FakeRpc.Snapshot(p["session_id"]!.GetValue<string>());
        rpc.Answers["session.transcript"] = _ => new JsonObject { ["rows"] = new JsonArray() };
        rpc.Answers["session.create"] = _ => FakeRpc.Snapshot("local-new");
        rpc.Answers["prompt.submit"] = _ => new JsonObject { ["status"] = "queued", ["admission_id"] = "a1" };
        return rpc;
    }

    private static List<ChatTrace.Line> Capture()
    {
        var lines = new List<ChatTrace.Line>();
        ChatTrace.Sink = line => { lock (lines) lines.Add(line); };
        return lines;
    }

    [Fact]
    public async Task Given_a_tab_on_the_lists_matrix_row_When_the_person_sends_Then_nothing_reaches_the_gateway_and_the_bubble_says_why()
    {
        // Given: the reported path. The local list's top row was a Matrix room's session, unmarked; a tab on it sent
        // straight to prompt.submit with no session.create, and the gateway ran it as the room's sender.
        var rpc = Rpc();
        var session = new ChatSession(rpc, "default", "20260101_000000_mx", true);
        session.ApplyListing(MatrixRow());
        await session.OpenAsync();

        // When
        await session.SendAsync("is this private?");

        // Then
        Assert.DoesNotContain(rpc.Calls, c => c.Method is "prompt.submit" or "session.create" or "image.attach_bytes" or "file.attach");
        var bubble = Assert.Single(session.Messages, m => m.Role == ChatRole.User);
        Assert.Equal(ChatSession.MessagingSendRefused("Matrix"), bubble.Error);
    }

    [Fact]
    public async Task Given_a_stored_chat_whose_open_reveals_a_messaging_source_When_the_first_send_opens_it_Then_nothing_is_submitted()
    {
        // Given: not opened yet and not listed, so the platform is only learnt while the send opens the chat.
        var rpc = Rpc();
        rpc.Answers["session.resume"] = _ =>
        {
            var snap = FakeRpc.Snapshot("tg-2");
            snap["info"] = new JsonObject { ["source"] = "telegram" };
            return snap;
        };
        var lines = Capture();
        var session = new ChatSession(rpc, "default", "tg-2", true) { TraceTag = "tab-tg" };

        // When
        await session.SendAsync("hello");

        // Then
        Assert.Contains(rpc.Calls, c => c.Method == "session.resume");
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "prompt.submit");
        Assert.Equal(ChatSession.MessagingSendRefused("Telegram"), session.Messages.Single(m => m.Role == ChatRole.User).Error);
        Assert.Contains(lines, l => l.Kind == "refuse" && l.Tab == "tab-tg" && l.Stored == "tg-2" && l.Source == "telegram");
        ChatTrace.Sink = null;
    }

    [Fact]
    public async Task Given_a_matrix_chat_with_a_turn_running_When_the_person_sends_Then_no_correction_reaches_the_turn()
    {
        // Given
        var rpc = Rpc();
        rpc.Answers["config.get"] = _ => new JsonObject { ["value"] = "interrupt" };
        var session = new ChatSession(rpc, "default", "20260101_000000_mx", true);
        session.ApplyListing(MatrixRow());
        await session.OpenAsync();
        await session.RefreshBusyModeAsync();
        session.HandleEvent(new GatewayEvent("message.start", "20260101_000000_mx", new JsonObject { ["turn_id"] = "t1" }));

        // When
        await session.SendAsync("stop that");

        // Then
        Assert.DoesNotContain(rpc.Calls, c => c.Method is "session.redirect" or "session.steer" or "prompt.submit");
    }

    [Fact]
    public async Task Given_a_resumed_chat_with_distinct_runtime_and_stored_ids_When_it_opens_Then_the_trace_names_both()
    {
        // Given
        var rpc = Rpc();
        rpc.Answers["session.resume"] = _ =>
        {
            var snap = FakeRpc.Snapshot("rt-1");
            snap["stored_session_id"] = "st-1";
            return snap;
        };
        var lines = Capture();
        var session = new ChatSession(rpc, "default", "st-1", true) { TraceTag = "tab-st" };

        // When
        await session.OpenAsync();

        // Then
        Assert.Contains(lines, l => l.Kind == "open" && l.Tab == "tab-st" && l.Stored == "st-1" && l.Runtime == "rt-1");
        ChatTrace.Sink = null;
    }

    [Fact]
    public async Task Given_a_matrix_chat_the_person_chose_send_anyway_for_When_they_send_Then_it_goes_to_that_session()
    {
        // Given
        var rpc = Rpc();
        var session = new ChatSession(rpc, "default", "20260101_000000_mx", true);
        session.ApplyListing(MatrixRow());
        await session.OpenAsync();
        session.AllowSendAnyway();

        // When
        await session.SendAsync("on purpose");

        // Then
        Assert.Equal("20260101_000000_mx", rpc.Last("prompt.submit")["session_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Given_a_session_whose_snapshot_names_a_messaging_source_When_the_person_sends_Then_it_is_refused_without_a_listing()
    {
        // Given
        var rpc = Rpc();
        rpc.Answers["session.resume"] = _ =>
        {
            var snap = FakeRpc.Snapshot("tg-1");
            snap["info"] = new JsonObject { ["source"] = "telegram" };
            return snap;
        };
        var session = new ChatSession(rpc, "default", "tg-1", true);
        await session.OpenAsync();

        // When
        await session.SendAsync("hello");

        // Then
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "prompt.submit");
        Assert.Equal(ChatSession.MessagingSendRefused("Telegram"), session.Messages.Single(m => m.Role == ChatRole.User).Error);
        Assert.Equal("telegram", session.MessagingPlatform);
    }

    [Fact]
    public async Task Given_a_new_chat_When_it_sends_Then_it_creates_its_own_session_and_submits_only_there()
    {
        // Given
        var rpc = Rpc();
        var lines = Capture();
        var session = new ChatSession(rpc, "default", null, true) { TraceTag = "tab-1" };

        // When
        await session.SendAsync("first");
        session.HandleEvent(new GatewayEvent("message.complete", "local-new", new JsonObject { ["status"] = "complete", ["text"] = "ok" }));
        await session.SendAsync("second");

        // Then
        Assert.Single(rpc.Calls, c => c.Method == "session.create");
        var submits = rpc.Calls.Where(c => c.Method == "prompt.submit").ToList();
        Assert.Equal(2, submits.Count);
        Assert.All(submits, c => Assert.Equal("local-new", c.Params["session_id"]!.GetValue<string>()));
        Assert.Contains(lines, l => l.Kind == "create" && l.Tab == "tab-1" && l.Runtime == "local-new" && l.Stored == "local-new");
        Assert.Equal(2, lines.Count(l => l.Kind == "submit" && l.Runtime == "local-new"));
        ChatTrace.Sink = null;
    }

    [Fact]
    public async Task Given_a_new_chat_When_a_listing_for_another_session_is_applied_Then_it_still_creates_its_own_session()
    {
        // Given: hypothesis (a), a new chat picking up its machine's newest row.
        var rpc = Rpc();
        var session = new ChatSession(rpc, "default", null, true);
        session.ApplyListing(MatrixRow());

        // When
        await session.SendAsync("mine");

        // Then
        Assert.Contains(rpc.Calls, c => c.Method == "session.create");
        Assert.Equal("local-new", rpc.Last("prompt.submit")["session_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Given_a_new_chat_whose_create_answer_names_no_session_When_it_sends_Then_nothing_is_submitted()
    {
        // Given: the hard rule, a new chat only ever sends to what its own session.create returned.
        var rpc = Rpc();
        rpc.Answers["session.create"] = _ => new JsonObject();
        var session = new ChatSession(rpc, "default", null, true);

        // When
        await session.SendAsync("mine");

        // Then
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "prompt.submit");
        Assert.Equal(ChatSession.NoOwnSession, session.Messages.Single(m => m.Role == ChatRole.User).Error);
    }

    private static (GatewayService, FakeTransport) Gateway()
    {
        var transport = new FakeTransport();
        transport.AutoAnswer(f => f["method"]?.GetValue<string>() switch
        {
            "session.create" => FakeRpc.Snapshot("local-created"),
            "session.resume" => FakeRpc.Snapshot(f["params"]!["session_id"]!.GetValue<string>()),
            "session.transcript" => new JsonObject { ["rows"] = new JsonArray() },
            _ => new JsonObject(),
        });
        transport.PushReady();
        var connector = new GatewayConnector(null,
            ensure: (_, _) => Task.FromResult(new GatewayEnsureResult
            {
                State = "ready",
                Endpoint = new GatewayEndpoint { ApiOrigin = "http://127.0.0.1:1", InstanceId = "i", ProfileId = "/p", RuntimeProtocol = 1, Capabilities = ["session-authority-v1"] },
            }),
            dialLocal: (_, _) => Task.FromResult<IMessageTransport>(transport));
        return (new GatewayService(new GatewayTarget.Local(), connector), transport);
    }

    private static IEnumerable<JsonObject> Sent(FakeTransport t, string method) =>
        t.AllSent.Where(f => f["method"]?.GetValue<string>() == method);

    [Fact]
    public async Task Given_a_remote_matrix_chat_open_and_the_local_list_topped_by_a_matrix_row_When_a_new_local_chat_sends_Then_it_creates_locally()
    {
        // Given: hypothesis (b), the user's sequence. A remote Matrix-origin chat is open; this device's newest row is a
        // Matrix room's session; the listing is keyed by machine. Then a new chat on this device.
        var tabs = new TabStore();
        var (local, localWire) = Gateway();
        var (remote, remoteWire) = Gateway();
        await local.ConnectAsync();
        await remote.ConnectAsync();
        using var hub = new ChatHub(local, tabs);
        hub.AddGateway("studio", remote);
        var rows = new Dictionary<SessionRef, SessionRow>
        {
            [new SessionRef("default", "old-mx", "studio")] = MatrixRow("old-mx", "studio"),
            [new SessionRef("default", "20260101_000000_mx")] = MatrixRow(),
        };
        hub.Listing = r => rows.GetValueOrDefault(r);
        var remoteTab = tabs.OpenSession(new SessionRef("default", "old-mx", "studio"), "old");
        await hub.Get(remoteTab.Id)!.OpenAsync();
        hub.ListingChanged(GatewayRegistry.LocalId);
        hub.ListingChanged("studio");

        // When
        var fresh = tabs.NewChat("default");
        var session = hub.Get(fresh.Id)!;
        await session.SendAsync("a private question");

        // Then
        Assert.Null(fresh.Session);
        Assert.Single(Sent(localWire, "session.create"));
        var submit = Assert.Single(Sent(localWire, "prompt.submit"));
        Assert.Equal("local-created", submit["params"]!["session_id"]!.GetValue<string>());
        Assert.Empty(Sent(remoteWire, "prompt.submit"));
        Assert.Null(session.MessagingPlatform);
        Assert.Equal(new SessionRef("default", "local-created"), tabs.Find(fresh.Id)!.Session);
    }

    [Fact]
    public void Given_trace_lines_When_written_to_a_file_Then_each_is_one_line_with_ids_and_source_and_the_file_stays_small()
    {
        // Given
        var path = Path.Combine(Path.GetTempPath(), $"mercury-trace-{Guid.NewGuid():N}.log");
        var sink = ChatTrace.FileSink(path, maxBytes: 400);

        try
        {
            // When
            for (var i = 0; i < 20; i++) sink(new ChatTrace.Line(Now, "submit", "tab-1", "default", "stored-1", "run\n1", "matrix"));
            var text = File.ReadAllText(path);

            // Then
            Assert.True(new FileInfo(path).Length <= 400 + 200);
            var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Last();
            Assert.Contains("submit tab=tab-1 profile=default stored=stored-1 runtime=run 1 source=matrix", line);
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".1");
        }
    }
}
