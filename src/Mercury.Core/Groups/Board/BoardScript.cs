using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Mercury.Core.Groups.Board;

/// <summary>What one group's entry in an agent's check script has baked in: everything but secrets. <see cref="EveryMinutes"/> is not
/// part of the script; the agent's job runs at the shortest of its groups'.</summary>
public sealed record BoardScriptValues(string GroupId, string GroupName, BoardKind Kind, string Url, string? Project, string User, int EveryMinutes = BoardConfig.DefaultEvery);

/// <summary>
/// The board-neutral check script Mercury writes into each agent's <c>&lt;profile home&gt;/scripts/</c>: ONE stdlib-only Python file
/// (template <c>board_watch.py</c>, embedded) per agent that covers every group the agent is in, with each group's values baked in
/// as one JSON list. Its first line is a version marker, and a script on a machine is current only when it is exactly the text Mercury
/// would write now, so any change to the template or the values reads as Outdated. Contract: <c>docs/board-watch-protocol.md</c>.
/// </summary>
public static partial class BoardScript
{
    /// <summary>The template's version (its <c>SCRIPT_VERSION</c> and first-line marker). 4: one script per agent, all its groups.
    /// 5: honours the Mercury plugin's card claims (a card another chat of the agent works on is not handed to the Bot Chat).</summary>
    public const int Version = 5;

    private static readonly Lazy<string> Template = new(() =>
    {
        using var stream = typeof(BoardScript).Assembly.GetManifestResourceStream("Mercury.Core.Groups.Board.board_watch.py")
            ?? throw new InvalidOperationException("the board script template is missing from Mercury.Core");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().Replace("\r\n", "\n");
    });

    public static BoardScriptValues ValuesFor(BoardGroup group, BoardTarget target) =>
        new(group.Id, group.Name, group.Config.Kind, BoardConfig.CleanUrl(group.Config.Url), group.Config.Project, target.BoardUser ?? "", group.Config.EveryMinutes);

    /// <summary>The job's interval: the shortest among the groups (<see cref="BoardConfig.DefaultEvery"/> with none).</summary>
    public static int EveryMinutes(IReadOnlyList<BoardScriptValues> boards) => boards.Count == 0 ? BoardConfig.DefaultEvery : boards.Min(b => b.EveryMinutes);

    /// <summary>The script text for an agent's groups, in the groups' id order (so the same groups always read the same).</summary>
    public static string Render(IReadOnlyList<BoardScriptValues> boards)
    {
        var groups = new JsonArray([.. boards.OrderBy(b => b.GroupId, StringComparer.Ordinal).Select(v => (JsonNode)new JsonObject
        {
            ["id"] = v.GroupId,
            ["name"] = v.GroupName,
            ["kind"] = BoardConfig.KindKey(v.Kind),
            ["url"] = BoardConfig.CleanUrl(v.Url),
            ["project"] = v.Project?.Trim() ?? "",
            ["user"] = v.User.Trim(),
            ["token_env"] = BoardNames.TokenEnv(v.GroupId),
            ["url_env"] = BoardNames.UrlEnv(v.GroupId),
            ["user_env"] = BoardNames.UserEnv(v.GroupId),
            ["legacy_job"] = BoardNames.LegacyJobName(v.GroupId),
            ["legacy_script"] = BoardNames.LegacyScriptFile(v.GroupId),
        })]);
        var values = new Dictionary<string, string>
        {
            ["JOB_NAME"] = BoardNames.AgentJobName,
            ["STATE_NAME"] = BoardNames.AgentStateName,
            ["GROUPS"] = groups.ToJsonString(),
        };
        var text = Template.Value;
        foreach (var (name, value) in values) text = text.Replace($"\"__MERCURY_{name}__\"", PythonString(value), StringComparison.Ordinal);
        return text;
    }

    public static string Render(BoardScriptValues single) => Render([single]);

    /// <summary>The version a script's first line declares, or null when it isn't a board script.</summary>
    public static int? VersionOf(string? text)
    {
        var first = (text ?? "").Split('\n')[0].TrimEnd('\r');
        var m = Marker().Match(first);
        return m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    /// <summary>Is <paramref name="text"/> exactly what Mercury would write now (line endings aside)?</summary>
    public static bool IsCurrent(string? text, IReadOnlyList<BoardScriptValues> boards) =>
        text is not null && text.Replace("\r\n", "\n") == Render(boards);

    public static bool IsCurrent(string? text, BoardScriptValues single) => IsCurrent(text, [single]);

    /// <summary>A double-quoted Python string literal that reads back as <paramref name="value"/>, ASCII only.</summary>
    internal static string PythonString(string value)
    {
        var sb = new StringBuilder("\"");
        foreach (var rune in value.EnumerateRunes())
        {
            switch (rune.Value)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case < 0x20 or 0x7F: sb.Append(CultureInfo.InvariantCulture, $"\\x{rune.Value:X2}"); break;
                case < 0x7F: sb.Append((char)rune.Value); break;
                case <= 0xFFFF: sb.Append(CultureInfo.InvariantCulture, $"\\u{rune.Value:X4}"); break;
                default: sb.Append(CultureInfo.InvariantCulture, $"\\U{rune.Value:X8}"); break;
            }
        }
        return sb.Append('"').ToString();
    }

    [GeneratedRegex(@"^# mercury-board-watch v(\d+)$")]
    private static partial Regex Marker();
}
