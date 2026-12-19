using System.Text.Json.Nodes;

namespace Mercury.Core.Preview;

/// <summary>
/// The answers the agent's tools wait for. Both frames carry a string result: <c>{ "value": "&lt;json text&gt;" }</c>, where the value is
/// the JSON of the outcome and an empty string means "nothing there" (the tool then reports that no preview tab answered).
/// The wording of the refusals is the reference client's, so the agent reacts the same way.
/// </summary>
public static class PreviewDriveReply
{
    public const string NothingOpen = "No live page is open in the in-app browser — open one with open_preview first.";

    public const string NotActive = "The in-app browser only takes actions in the session the user is looking at.";

    public const string Navigated = "The page stopped answering right after — it is probably navigating. Call elements to see where you landed.";

    public const string Unanswered = "The page did not answer in time, so no input was sent. Call elements to see whether it is still the same page.";

    public const string Loading = "Page is loading — call elements to see what is on it.";

    public const string NotReady = "The page isn't ready yet — it is still loading. Try again in a moment.";

    public const string VaultUnavailable = "The in-app browser page could not complete the secure vault operation. Mercury can't fill a vault login into the preview pane yet.";

    /// <summary>Mercury runs a page's own scripts only for a page from this Mac, in a frame it wrote the driver into.</summary>
    public const string WebAddress = "This preview shows a web address in a sandboxed frame Mercury can't act inside. Open a page from this Mac (an HTML file) to drive it, or use the browser_* tools for a live site.";

    public const string RemotePage = "This page came from another machine and runs with no scripts here, so Mercury can't act on it. Open it on that machine, or ask for a copy on this Mac.";

    public const string NotAPage = "This preview is an image, a PDF or the page's source, not a page with controls: there is nothing to click or type into.";

    public const string Missing = "This file no longer exists, so there is no page to act on.";

    public const string Folded = "The preview pane is folded, so its page isn't on screen. Open the page with desktop_preview (that shows the pane), then try again.";

    /// <summary>The tool's string result.</summary>
    public static JsonObject Value(JsonNode? outcome) =>
        new() { ["value"] = outcome is null ? "" : outcome.ToJsonString() };

    public static JsonObject Fail(string error) => new() { ["error"] = error, ["success"] = false };

    /// <summary>An answer to a verb the pane performed itself.</summary>
    public static JsonObject Acted(string acted, string? note = null)
    {
        var r = new JsonObject { ["acted"] = acted };
        if (note is not null) r["note"] = note;
        r["success"] = true;
        return r;
    }

    /// <summary>
    /// What the agent hears when the page doesn't answer a command: a verb that acts counts as done (the page most likely
    /// navigated away, taking the engine with it), a read that did nothing says so.
    /// </summary>
    public static JsonObject Silent(PreviewDriveRequest request) =>
        request.Acts ? Acted(request.Action, Navigated) : Fail(Unanswered);

    public const int ReadMaxChars = 24_000;

    /// <summary>One read of the page text, windowed by offset like the reference client (<c>start</c> from 0, <c>count</c> capped).</summary>
    public static JsonObject Window(JsonObject basis, string text, PreviewReadRequest request)
    {
        var total = text.Length;
        var from = Math.Max(0, Math.Min(request.Start ?? 0, total));
        var want = Math.Min(Math.Max(1, request.Count ?? ReadMaxChars), ReadMaxChars);
        var to = Math.Max(from, Math.Min(from + want, total));
        var result = (JsonObject)basis.DeepClone();
        result["end"] = to;
        result["start"] = from;
        result["text"] = text[from..to];
        result["total_chars"] = total;
        return result;
    }
}
