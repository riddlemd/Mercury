using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;
using Mercury.Core.Preview;
using Mercury.Core.Sessions;

namespace Mercury.Tests;

/// <summary>Runs only with MERCURY_LIVE_GATEWAY=1. One tiny live turn in a HIDDEN chat, deleted afterwards.</summary>
public class PreviewDriveLiveTests
{
    private const string Secret = "ZEB-7731";

    [LiveFact]
    public async Task Given_a_hidden_chat_with_a_page_in_the_pane_When_the_agent_drives_and_reads_it_Then_the_gateways_frames_reach_us_and_our_answers_are_what_the_tools_expect()
    {
        // Given: a page open in the pane for a made-up chat tab, and a surface that answers the way the page's engine does
        var chat = Guid.NewGuid();
        var pane = new PreviewPaneState(collapsed: false);
        pane.Open(new PreviewTarget(PreviewKind.Html, "/tmp/mercury-live-page.html", "page.html", "/tmp/mercury-live-page.html"), chat, PreviewOrigin.Local);
        var surface = new FakeSurface
        {
            Answer = command => new FrameAnswer(FrameState.Answered, command["kind"]!.GetValue<string>() switch
            {
                "elements" => (JsonObject)JsonNode.Parse("""{"success":true,"title":"Launch","url":"about:srcdoc","elements":[{"ref":"btn-launch","role":"button","label":"Launch"}]}""")!,
                "click" => (JsonObject)JsonNode.Parse("""{"success":true,"acted":"clicked button \"Launch\"","url":"about:srcdoc","delta":{"same":1}}""")!,
                "read" => (JsonObject)JsonNode.Parse($$"""{"success":true,"title":"Launch","url":"about:srcdoc","text":"Mission status: LAUNCHED. Secret code: {{Secret}}"}""")!,
                _ => (JsonObject)JsonNode.Parse("""{"success":false,"error":"not on this page"}""")!,
            }),
        };
        var driver = new PreviewDriver(pane, surface, id => id == chat);

        await using var channel = await new GatewayConnector().ConnectAsync(new GatewayTarget.Local());
        var session = new ChatSession(channel, "default", null, true, hidden: true);
        var frames = new List<string>();
        session.Bridge.Handler = (request, ct) =>
        {
            lock (frames) frames.Add($"{request.Method}:{request.Params["action"]?.GetValue<string>()}");
            return driver.AnswerAsync(chat, request, ct);
        };
        channel.EventReceived += e =>
        {
            if (!string.IsNullOrEmpty(e.SessionId) && (session.RuntimeId is null || session.RuntimeId == e.SessionId)) session.HandleEvent(e);
        };
        channel.ServerRequestReceived = r => r.SessionId is { } id && session.RuntimeId == id && session.ClaimRequest(r);
        var http = new NativeHttpClient(channel.LocalEndpoint!);
        var actions = new SessionActions(channel, async (profile, path, ct) => (await http.GetAsync(path, null, ct: ct)).Body);
        string? created = null;
        try
        {
            // When
            await session.SendAsync("A web page is already open in my preview pane. Do exactly this and use no other tools: "
                + "1) call drive_preview with action=elements; 2) call drive_preview with action=click on the ref of the element labelled Launch; "
                + "3) call desktop_preview with action=read. Then reply with one line: the secret code printed in the page text.");
            created = session.StoredId;
            var deadline = DateTime.UtcNow.AddSeconds(150);
            string reply = "";
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(500);
                if (session.TurnLive) continue;
                reply = session.Messages.LastOrDefault(m => m.Role == ChatRole.Assistant)?.PlainText ?? "";
                if (reply.Length > 0) break;
            }

            // Then
            string[] seen;
            lock (frames) seen = [.. frames];
            Assert.True(seen.Contains("preview.act:elements") && seen.Contains("preview.act:click") && seen.Contains("preview.read:"),
                $"frames the gateway sent: [{string.Join(", ", seen)}]; error: {session.Error}; reply: {reply}");
            Assert.Contains(Secret, reply);
            Assert.Contains(surface.Ran, r => r.Command["kind"]!.GetValue<string>() == "click" && r.Command["ref"]!.GetValue<string>() == "btn-launch");
        }
        finally
        {
            // The chat is hidden and the test's own: it is deleted, never left behind.
            created ??= session.StoredId ?? session.RuntimeId;
            if (created is not null)
            {
                try { await session.DetachAsync(); } catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException) { }
                await actions.DeleteAsync("default", created);
            }
        }
    }
}
