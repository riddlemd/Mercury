using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace Mercury.Core.Groups.Board;

/// <summary>What one member's check script has baked in: everything but secrets.</summary>
public sealed record BoardScriptValues(string GroupId, string GroupName, BoardKind Kind, string Url, string? Project, string User);

/// <summary>
/// The board-neutral check script Mercury writes into each member's <c>&lt;profile home&gt;/scripts/</c>: a stdlib-only Python
/// file (template <c>board_watch.py</c>, embedded) with the group's values baked in. Its first line is a version marker, and a
/// script on a machine is current only when it is exactly the text Mercury would write now, so any change to the template or
/// the values reads as Outdated. Contract: <c>docs/board-watch-protocol.md</c>.
/// </summary>
public static partial class BoardScript
{
    /// <summary>The template's version (its <c>SCRIPT_VERSION</c> and first-line marker).</summary>
    public const int Version = 1;

    private static readonly Lazy<string> Template = new(() =>
    {
        using var stream = typeof(BoardScript).Assembly.GetManifestResourceStream("Mercury.Core.Groups.Board.board_watch.py")
            ?? throw new InvalidOperationException("the board script template is missing from Mercury.Core");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().Replace("\r\n", "\n");
    });

    public static BoardScriptValues ValuesFor(BoardGroup group, BoardTarget target) =>
        new(group.Id, group.Name, group.Config.Kind, BoardConfig.CleanUrl(group.Config.Url), group.Config.Project, target.BoardUser ?? "");

    /// <summary>The script text for one member.</summary>
    public static string Render(BoardScriptValues v)
    {
        var values = new Dictionary<string, string>
        {
            ["GROUP_ID"] = v.GroupId,
            ["GROUP_NAME"] = v.GroupName,
            ["BOARD_KIND"] = BoardConfig.KindKey(v.Kind),
            ["BOARD_URL"] = BoardConfig.CleanUrl(v.Url),
            ["BOARD_PROJECT"] = v.Project?.Trim() ?? "",
            ["BOARD_USER"] = v.User.Trim(),
            ["JOB_NAME"] = BoardNames.JobName(v.GroupId),
            ["TOKEN_ENV"] = BoardNames.TokenEnv(v.GroupId),
            ["URL_ENV"] = BoardNames.UrlEnv(v.GroupId),
            ["USER_ENV"] = BoardNames.UserEnv(v.GroupId),
        };
        var text = Template.Value;
        foreach (var (name, value) in values) text = text.Replace($"\"__MERCURY_{name}__\"", PythonString(value), StringComparison.Ordinal);
        return text;
    }

    /// <summary>The version a script's first line declares, or null when it isn't a board script.</summary>
    public static int? VersionOf(string? text)
    {
        var first = (text ?? "").Split('\n')[0].TrimEnd('\r');
        var m = Marker().Match(first);
        return m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    /// <summary>Is <paramref name="text"/> exactly what Mercury would write now (line endings aside)?</summary>
    public static bool IsCurrent(string? text, BoardScriptValues values) =>
        text is not null && text.Replace("\r\n", "\n") == Render(values);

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
