using System.Text.Json.Nodes;
using Mercury.Core.Gateway;

namespace Mercury.Core.Preview;

/// <summary>
/// The agent's <c>desktop_preview</c> tool, as the gateway tells a client: a <c>preview.open</c> event
/// (<c>{url, label}</c>; the url is a web address, a bare domain, a <c>localhost</c> server or a file path) and a
/// <c>preview.close</c> event (<c>{url}</c>, empty closes every tab). The reference client honours either only for a chat
/// that is on screen: a background chat must not pull the pane open (it may offer, never hijack).
/// </summary>
public static class PreviewGatewayEvents
{
    public const string Open = "preview.open", Close = "preview.close";

    public static bool IsPreviewEvent(string type) => type is Open or Close;

    /// <summary>Applies one event for the chat tab <paramref name="owner"/>; true when it changed the pane.</summary>
    public static bool Apply(PreviewPaneState pane, GatewayEvent e, Guid owner, bool onScreen, PreviewOrigin origin, string home,
        Func<string, bool>? exists = null, Func<string, bool>? isDirectory = null)
    {
        if (!onScreen || e.Payload is not JsonObject payload) return false;
        var url = (payload["url"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "").Trim();
        if (e.Type == Close)
        {
            if (url.Length == 0) return pane.CloseAgent(owner, []) > 0;
            var resolved = PreviewTargets.Resolve(url, origin.Cwd, home, exists, isDirectory).Target;
            List<string> candidates = [url];
            if (resolved is not null) candidates.AddRange([resolved.Source, resolved.Location]);
            return pane.CloseAgent(owner, candidates) > 0;
        }
        if (e.Type != Open) return false;
        if (PreviewTargets.Resolve(url, origin.Cwd, home, exists, isDirectory).Target is not { } target) return false;
        var label = (payload["label"] is JsonValue l && l.TryGetValue<string>(out var text) ? text : "").Trim();
        pane.Open(label.Length > 0 ? target with { Label = label } : target, owner, origin);
        return true;
    }
}
