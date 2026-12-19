using System.Text.Json.Nodes;
using Mercury.Core.Gateway;

namespace Mercury.Core.Preview;

/// <summary>Whether the frame in the pane answered a command.</summary>
public enum FrameState
{
    /// <summary>The page's engine answered: <see cref="FrameAnswer.Result"/> is its result.</summary>
    Answered,
    /// <summary>The frame is there but stopped answering (it navigated, or the page broke).</summary>
    Silent,
    /// <summary>No frame is on screen for the tab, or its engine never said it was ready.</summary>
    NoFrame,
}

public sealed record FrameAnswer(FrameState State, JsonObject? Result = null)
{
    /// <summary>The page bridge's JSON (<c>{state, result}</c>); anything unreadable counts as no frame.</summary>
    public static FrameAnswer FromJson(string? json)
    {
        try
        {
            if (JsonNode.Parse(json ?? "") is not JsonObject o || o["state"]?.GetValue<string>() is not { } state) return new(FrameState.NoFrame);
            return state switch
            {
                "answered" when o["result"] is JsonObject result => new(FrameState.Answered, result),
                "silent" => new(FrameState.Silent),
                _ => new(FrameState.NoFrame),
            };
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or FormatException) { return new(FrameState.NoFrame); }
    }
}

/// <summary>Where a command meets the page: the window's pane runs it inside the tab's frame.</summary>
public interface IPreviewSurface
{
    Task<FrameAnswer> RunAsync(Guid previewTabId, JsonObject command, CancellationToken ct);
}

/// <summary>
/// Answers the agent's preview tools for one chat tab (<c>drive_preview</c> / <c>annotate_preview</c> as <c>preview.act</c>, and
/// <c>desktop_preview</c> read as <c>preview.read</c>). The rules are the reference client's: only the chat the user is looking at is
/// acted on, a read is of the tab in front, and a refusal is said in words rather than dropped. What Mercury can't reach (a web
/// address in a frame, an image, a page from another machine) is refused with the reason, never a silent success.
/// </summary>
public sealed class PreviewDriver(PreviewPaneState pane, IPreviewSurface surface, Func<Guid, bool> isActiveChat)
{
    /// <summary>Handles a <c>preview.act</c> / <c>preview.read</c> frame for the chat tab <paramref name="chat"/>; the result object the tool waits for.</summary>
    public Task<JsonObject?> AnswerAsync(Guid chat, GatewayServerRequest request, CancellationToken ct) => request.Method switch
    {
        "preview.act" => ActAsync(chat, PreviewDriveRequest.Parse(request.Params), ct),
        "preview.read" => ReadAsync(chat, PreviewReadRequest.Parse(request.Params), ct),
        _ => Task.FromResult<JsonObject?>(null),
    };

    /// <summary>Why a tab can't be acted in, or null when it can be (a page from this Mac, drawn live, with the pane showing).</summary>
    public string? NotDrivable(PreviewTab tab) =>
        tab.Missing ? PreviewDriveReply.Missing
        : tab.Target.Kind == PreviewKind.Url ? PreviewDriveReply.WebAddress
        : tab.Target.Kind != PreviewKind.Html || tab.ShowSource ? PreviewDriveReply.NotAPage
        : !tab.Origin.IsLocal ? PreviewDriveReply.RemotePage
        : pane.Collapsed ? PreviewDriveReply.Folded
        : null;

    private async Task<JsonObject?> ActAsync(Guid chat, PreviewDriveRequest request, CancellationToken ct)
    {
        // The vault's secure fill is its own transport (open / evaluate / close of an opaque target); Mercury has none.
        if (request.IsVault) return Done(PreviewDriveReply.Fail(PreviewDriveReply.VaultUnavailable));
        // A background chat's turn must never reach into the page the user is working in: offer, don't hijack.
        if (!isActiveChat(chat)) return Done(PreviewDriveReply.Fail(PreviewDriveReply.NotActive));
        if (!request.IsKnown) return Done(PreviewDriveReply.Fail($"Unknown action: {request.Action}"));
        if (pane.SelectedFor(chat) is not { } front) return Done(PreviewDriveReply.Fail(PreviewDriveReply.NothingOpen));

        if (request.Action == "reload")
        {
            pane.Reload(front.Id);
            return Done(PreviewDriveReply.Acted("reload", PreviewDriveReply.Loading));
        }
        if (NotDrivable(front) is { } reason) return Done(PreviewDriveReply.Fail(reason));

        var answer = await surface.RunAsync(front.Id, request.ToCommand(), ct).ConfigureAwait(false);
        return Done(answer.State switch
        {
            FrameState.Answered when answer.Result is { } result => Locate(result, front),
            FrameState.Silent => PreviewDriveReply.Silent(request),
            _ => PreviewDriveReply.Fail(PreviewDriveReply.NotReady),
        });
    }

    /// <summary>A page drawn from <c>srcdoc</c> reports <c>about:srcdoc</c> as its address; the agent should hear the page's own.</summary>
    internal static JsonObject Locate(JsonObject result, PreviewTab tab)
    {
        if (result["url"] is JsonValue v && v.TryGetValue<string>(out var url) && url.StartsWith("about:srcdoc", StringComparison.Ordinal))
            result["url"] = tab.Target.Location + url["about:srcdoc".Length..];
        return result;
    }

    private async Task<JsonObject?> ReadAsync(Guid chat, PreviewReadRequest request, CancellationToken ct)
    {
        var visible = pane.VisibleTo(chat);
        // Nothing open answers with no value: the tool says that no preview tab answered.
        if (pane.SelectedFor(chat) is not { } tab) return PreviewDriveReply.Value(null);
        var target = tab.Target;
        var basis = new JsonObject
        {
            ["kind"] = target.Kind == PreviewKind.Url ? "url" : "file",
            ["title"] = target.Label,
            ["url"] = target.Location,
        };
        if (target.IsFile) basis["path"] = target.Location;
        if (visible.Count > 1)
        {
            basis["active_tab_id"] = tab.Id.ToString();
            basis["tabs"] = new JsonArray([.. visible.Select(t => (JsonNode)new JsonObject
            {
                ["id"] = t.Id.ToString(),
                ["kind"] = t.Target.Kind == PreviewKind.Url ? "url" : "file",
                ["label"] = t.Target.Label,
                ["url"] = t.Target.Location,
            })]);
        }

        string? note = IdentityNote(tab);
        var text = "";
        if (note is null)
        {
            var answer = await surface.RunAsync(tab.Id, new JsonObject { ["kind"] = "read" }, ct).ConfigureAwait(false);
            if (answer is { State: FrameState.Answered, Result: { } page } && page["text"] is JsonValue t && t.TryGetValue<string>(out var s))
            {
                text = s;
                if (page["title"] is JsonValue ti && ti.TryGetValue<string>(out var title) && title.Length > 0) basis["title"] = title;
                if (Locate(page, tab)["url"] is JsonValue pu && pu.TryGetValue<string>(out var pageUrl)) basis["url"] = pageUrl;
            }
            else note = "The page has not finished loading — retry in a moment.";
        }
        if (note is not null)
        {
            if (visible.Count > 1) note += " Multiple preview tabs are open; this read used the one in front (see tabs).";
            basis["note"] = note;
            if (target.Kind == PreviewKind.Url) basis["surface"] = "iframe";
        }
        else if (visible.Count > 1) basis["note"] = "Multiple preview tabs are open; this read used the one in front (see tabs).";
        return PreviewDriveReply.Value(PreviewDriveReply.Window(basis, text, request));
    }

    /// <summary>What a tab answers when its page text can't be read: who it is, and which tool does read it.</summary>
    private string? IdentityNote(PreviewTab tab) =>
        tab.Missing ? PreviewDriveReply.Missing
        : tab.Target.Kind == PreviewKind.Url ? "Page text isn't readable here: Mercury shows a web address in a sandboxed cross-origin frame. Read this URL with web_extract or browser_exec instead."
        : tab.Target.Kind != PreviewKind.Html || tab.ShowSource ? "File preview — read the file itself with read_file."
        : !tab.Origin.IsLocal ? "A page from another machine runs with no scripts here, so its text can't be read from the pane. Read the file itself with read_file."
        : pane.Collapsed ? PreviewDriveReply.Folded
        : null;

    private static JsonObject Done(JsonObject outcome) => PreviewDriveReply.Value(outcome);
}
