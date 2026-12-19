using System.Text.Json.Nodes;

namespace Mercury.Core.Preview;

/// <summary>
/// One <c>preview.act</c> frame: the fields <c>drive_preview</c> and <c>annotate_preview</c> send (read from
/// <c>tools/drive_preview_tool.py</c> and <c>tools/annotate_preview_tool.py</c>, which keep only the fields they were given).
/// </summary>
public sealed record PreviewDriveRequest(string Action, string? Ref, string? Selector, string? Text, string? Key, bool Submit, bool Full, string? To, int? Amount, int? Max, bool AllowShortcut)
{
    /// <summary>The verbs the page-side engine performs (the reference client's <c>kind</c>s).</summary>
    public static readonly IReadOnlySet<string> PageVerbs = new HashSet<string>
    {
        "elements", "click", "hover", "type", "scroll", "press", "strobe", "pin", "unpin", "hold",
    };

    /// <summary>The verbs the pane itself performs on its tab.</summary>
    public static readonly IReadOnlySet<string> NavVerbs = new HashSet<string> { "back", "forward", "reload" };

    public const string Vault = "vault";

    public bool IsVault => Action == Vault;

    public bool IsKnown => PageVerbs.Contains(Action) || NavVerbs.Contains(Action) || IsVault;

    /// <summary>A verb that changes the page: when the page then stops answering it has probably navigated, so the action
    /// counts as done. A read or a mark that gets no answer did nothing.</summary>
    public bool Acts => Action is "click" or "hover" or "type" or "scroll" or "press" or "back" or "forward";

    public static PreviewDriveRequest Parse(JsonObject p) => new(
        (Str(p, "action") ?? "").Trim().ToLowerInvariant(), Str(p, "ref"), Str(p, "selector"), Str(p, "text"), Str(p, "key"),
        Flag(p, "submit"), Flag(p, "full"), Str(p, "to"), Int(p, "amount"), Int(p, "max"), Flag(p, "allow_shortcut"));

    /// <summary>The command the engine in the page runs (<c>kind</c> is the verb; the rest is its payload).</summary>
    public JsonObject ToCommand()
    {
        var c = new JsonObject { ["kind"] = Action };
        if (Ref is not null) c["ref"] = Ref;
        if (Selector is not null) c["selector"] = Selector;
        if (Text is not null) c["text"] = Text;
        if (Key is not null) c["key"] = Key;
        if (Submit) c["submit"] = true;
        if (Full) c["full"] = true;
        if (To is not null) c["to"] = To;
        if (Amount is { } a) c["amount"] = a;
        if (Max is { } m) c["max"] = m;
        if (AllowShortcut) c["allowShortcut"] = true;
        return c;
    }

    internal static string? Str(JsonObject p, string key) => p[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    internal static bool Flag(JsonObject p, string key) => p[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    internal static int? Int(JsonObject p, string key) =>
        p[key] is JsonValue v ? v.TryGetValue<int>(out var i) ? i : v.TryGetValue<double>(out var d) && double.IsFinite(d) ? (int)d : null : null;
}

/// <summary>One <c>preview.read</c> frame: a window of the page's text, by character offset.</summary>
public sealed record PreviewReadRequest(int? Start, int? Count)
{
    public static PreviewReadRequest Parse(JsonObject p) => new(PreviewDriveRequest.Int(p, "start"), PreviewDriveRequest.Int(p, "count"));
}
