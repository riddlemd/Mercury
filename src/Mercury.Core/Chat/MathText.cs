using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Mercury.Core.Chat;

/// <summary>One formula found in a reply: its TeX, whether it is display math, and the text as written.</summary>
public sealed record MathSpan(string Tex, bool Display, string Source);

/// <summary>The reply with each formula swapped for a plain-word token, and the formulas themselves.</summary>
public sealed record MathExtraction(string Text, IReadOnlyList<MathSpan> Spans, string Prefix);

/// <summary>
/// Finds the math in a reply the way Hermes desktop does: <c>$…$</c> inline, <c>$$…$$</c>, <c>\[…\]</c> and
/// <c>\(…\)</c> (one or two leading backslashes) and a <c>```math</c> fence. Prices (<c>$5 and $10</c>,
/// <c>R$ 12</c>) and shell variables are not math, a <c>\$</c> is a dollar sign, and code (fences and inline code)
/// is never read. The formulas are lifted out before markdown runs, so its emphasis and escape rules cannot damage
/// the TeX, and put back as elements the page typesets once the reply has stopped streaming.
/// </summary>
public static class MathText
{
    private static readonly Regex s_fence = new(@"^[ ]{0,3}(`{3,}|~{3,})(.*)$", RegexOptions.Compiled);
    private static readonly Regex s_cjk = new(@"[\u3000-\u303f\u3040-\u30ff\u3400-\u4dbf\u4e00-\u9fff\uf900-\ufaff\uac00-\ud7af\uff00-\uffef]", RegexOptions.Compiled);
    private static readonly Regex s_trailingOperator = new(@"[+\-*/=<>^_,;:(]$", RegexOptions.Compiled);
    private static readonly Regex s_mathSignal = new(@"\\[A-Za-z]+|[+*/=<>^_{}]", RegexOptions.Compiled);
    private static readonly Regex s_completeStart = new(@"^[\p{L}\p{N}\\{(\[|+\-=_^]", RegexOptions.Compiled);

    /// <summary>Lifts every formula out of <paramref name="markdown"/>.</summary>
    public static MathExtraction Extract(string markdown)
    {
        var prefix = "mercurymath";
        while (markdown.Contains(prefix, StringComparison.Ordinal)) prefix += "q";
        if (markdown.IndexOf('$') < 0 && markdown.IndexOf('\\') < 0 && !markdown.Contains("math", StringComparison.OrdinalIgnoreCase))
            return new MathExtraction(markdown, [], prefix);

        var spans = new List<MathSpan>();
        var output = new StringBuilder(markdown.Length);
        string Lift(MathSpan span)
        {
            spans.Add(span);
            return $"{prefix}{spans.Count - 1}z";
        }

        var lines = SplitLines(markdown);
        var prose = new StringBuilder();
        void FlushProse()
        {
            if (prose.Length == 0) return;
            output.Append(Scan(prose.ToString(), Lift));
            prose.Clear();
        }

        for (var i = 0; i < lines.Count; i++)
        {
            var match = s_fence.Match(lines[i].TrimEnd('\r', '\n'));
            if (!match.Success || (match.Groups[1].Value[0] == '`' && match.Groups[2].Value.Contains('`')))
            {
                prose.Append(lines[i]);
                continue;
            }
            // A fence: through its closing line (or the end while it is still being written).
            var marker = match.Groups[1].Value;
            var end = lines.Count;
            for (var j = i + 1; j < lines.Count; j++)
            {
                var close = s_fence.Match(lines[j].TrimEnd('\r', '\n'));
                if (close.Success && close.Groups[1].Value[0] == marker[0] && close.Groups[1].Value.Length >= marker.Length
                    && string.IsNullOrWhiteSpace(close.Groups[2].Value))
                {
                    end = j + 1;
                    break;
                }
            }
            FlushProse();
            var block = string.Concat(lines.Skip(i).Take(end - i));
            var closed = end - i >= 2 && end <= lines.Count && s_fence.Match(lines[end - 1].TrimEnd('\r', '\n')) is { Success: true } c
                && string.IsNullOrWhiteSpace(c.Groups[2].Value) && c.Groups[1].Value[0] == marker[0];
            if (closed && match.Groups[2].Value.Trim().Equals("math", StringComparison.OrdinalIgnoreCase))
            {
                var body = string.Concat(lines.Skip(i + 1).Take(end - i - 2));
                if (body.Trim().Length > 0)
                {
                    var trailing = block.EndsWith('\n') ? "\n" : "";
                    output.Append(Lift(new MathSpan(body.Trim(), true, block.TrimEnd('\r', '\n')))).Append(trailing);
                    i = end - 1;
                    continue;
                }
            }
            output.Append(block);
            i = end - 1;
        }
        FlushProse();
        return new MathExtraction(output.ToString(), spans, prefix);
    }

    /// <summary>Puts the formulas back into rendered HTML as elements the page typesets; the source text stays inside, so
    /// a reply still streaming (or a formula KaTeX cannot read) shows what was written.</summary>
    public static string Restore(string html, MathExtraction extraction)
    {
        if (extraction.Spans.Count == 0) return html;
        return Regex.Replace(html, Regex.Escape(extraction.Prefix) + @"(\d+)z", m =>
        {
            var index = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            if (index >= extraction.Spans.Count) return m.Value;
            var span = extraction.Spans[index];
            return $"<span class=\"math {(span.Display ? "math-display" : "math-inline")}\" data-tex=\"{WebUtility.HtmlEncode(span.Tex)}\">{WebUtility.HtmlEncode(span.Source)}</span>";
        });
    }

    private static List<string> SplitLines(string text)
    {
        var lines = new List<string>();
        var start = 0;
        while (start < text.Length)
        {
            var nl = text.IndexOf('\n', start);
            var end = nl < 0 ? text.Length : nl + 1;
            lines.Add(text[start..end]);
            start = end;
        }
        return lines;
    }

    private static string Scan(string s, Func<MathSpan, string> lift)
    {
        var sb = new StringBuilder(s.Length);
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '\\')
            {
                if (TryBracket(s, i, lift, out var after, out var token)) { sb.Append(token); i = after; continue; }
                // An escape pair stays as it is: `\$` is a dollar sign, `\\` a backslash.
                var take = i + 1 < s.Length ? 2 : 1;
                sb.Append(s, i, take);
                i += take;
                continue;
            }
            if (c == '`')
            {
                var run = RunLength(s, i, '`');
                var close = CodeSpanEnd(s, i, run);
                var stop = close < 0 ? i + run : close;
                sb.Append(s, i, stop - i);
                i = stop;
                continue;
            }
            if (c == '$')
            {
                if (i + 1 < s.Length && s[i + 1] == '$')
                {
                    var close = FindDisplayClose(s, i + 2);
                    if (close > i + 2 && s[(i + 2)..close].Trim().Length > 0)
                    {
                        sb.Append(lift(new MathSpan(s[(i + 2)..close].Trim(), true, s[i..(close + 2)])));
                        i = close + 2;
                    }
                    else
                    {
                        sb.Append("$$");
                        i += 2;
                    }
                    continue;
                }
                if (TrySingle(s, i, out var closing))
                {
                    sb.Append(lift(new MathSpan(s[(i + 1)..closing].Trim(), false, s[i..(closing + 1)])));
                    i = closing + 1;
                    continue;
                }
            }
            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }

    // `\[…\]` / `\\[…\\]` (display, may span lines) and `\(…\)` (inline, one line).
    private static bool TryBracket(string s, int i, Func<MathSpan, string> lift, out int after, out string token)
    {
        after = i;
        token = "";
        var slashes = RunLength(s, i, '\\');
        if (slashes > 2 || i + slashes >= s.Length) return false;
        var open = s[i + slashes];
        if (open is not ('[' or '(')) return false;
        var closer = open == '[' ? "]" : ")";
        var from = i + slashes + 1;
        for (var j = from; j < s.Length; j++)
        {
            if (open == '(' && s[j] == '\n') return false;
            if (s[j] != '\\') continue;
            var run = RunLength(s, j, '\\');
            if (run <= 2 && j + run < s.Length && s[j + run] == closer[0])
            {
                var body = s[from..j].Trim();
                if (body.Length == 0) return false;
                after = j + run + 1;
                token = lift(new MathSpan(body, open == '[', s[i..after]));
                return true;
            }
            j += run - 1;
        }
        return false;
    }

    private static int RunLength(string s, int start, char c)
    {
        var n = 0;
        while (start + n < s.Length && s[start + n] == c) n++;
        return n;
    }

    // The end (exclusive) of the code span opened by a backtick run, or -1: an unclosed run is literal backticks.
    private static int CodeSpanEnd(string s, int start, int run)
    {
        var j = start + run;
        while (j < s.Length)
        {
            if (s[j] == '\n' && j + 1 < s.Length && IsBlankFrom(s, j + 1)) return -1;
            if (s[j] != '`') { j++; continue; }
            var len = RunLength(s, j, '`');
            if (len == run) return j + len;
            j += len;
        }
        return -1;
    }

    private static bool IsBlankFrom(string s, int start)
    {
        for (var j = start; j < s.Length && s[j] != '\n'; j++)
            if (s[j] is not (' ' or '\t' or '\r')) return false;
        return true;
    }

    private static bool IsEscapedAt(string s, int index)
    {
        var slashes = 0;
        for (var j = index - 1; j >= 0 && s[j] == '\\'; j--) slashes++;
        return slashes % 2 == 1;
    }

    private static int FindDisplayClose(string s, int from)
    {
        for (var j = from; j + 1 < s.Length; j++)
            if (s[j] == '$' && s[j + 1] == '$' && !IsEscapedAt(s, j)) return j;
        return -1;
    }

    // The unescaped, unpaired `$` on the same line that would close an inline formula opened at `open`.
    private static int FindClosingSingle(string s, int open)
    {
        for (var j = open + 1; j < s.Length && s[j] != '\n'; j++)
        {
            if (s[j] != '$' || IsEscapedAt(s, j)) continue;
            if (s[j - 1] == '$' || (j + 1 < s.Length && s[j + 1] == '$')) continue;
            return j;
        }
        return -1;
    }

    // `$5` hugs its digits; `R$ 12` and `US$ 1,200` are a letter, the sign, a space and a digit.
    private static bool IsCurrencyOpener(string s, int index)
    {
        if (s[index] != '$' || IsEscapedAt(s, index)) return false;
        if ((index > 0 && s[index - 1] == '$') || (index + 1 < s.Length && s[index + 1] == '$')) return false;
        if (index + 1 < s.Length && char.IsDigit(s[index + 1])) return true;
        return index + 2 < s.Length && s[index + 1] is ' ' or '\u00a0' && char.IsDigit(s[index + 2])
            && index > 0 && s[index - 1] is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z');
    }

    private static bool OpensCompleteInline(string s, int open)
    {
        var close = FindClosingSingle(s, open);
        return close >= 0 && s_completeStart.IsMatch(s[(open + 1)..close]);
    }

    private static bool IsLikelyNumericMath(string body, char following)
    {
        var value = body.Trim();
        if (value.Length == 0 || !char.IsDigit(value[0]) && !char.IsNumber(value[0])) return false;
        if (s_trailingOperator.IsMatch(value)) return false;
        if (value.Contains("http://", StringComparison.OrdinalIgnoreCase) || value.Contains("https://", StringComparison.OrdinalIgnoreCase)) return false;
        if (following != '\0' && char.IsNumber(following)) return false;
        if (following != '\0' && (char.IsLetter(following) || following == '\\')) return s_mathSignal.IsMatch(value);
        return true;
    }

    private static bool TrySingle(string s, int open, out int close)
    {
        close = FindClosingSingle(s, open);
        if (close < 0) return false;
        var body = s[(open + 1)..close];
        if (body.Trim().Length == 0) return false;
        // Prose around two dollar signs, not a formula: a CJK sentence, or `$HOME and $PATH` (ends on a space).
        if (s_cjk.IsMatch(body)) return false;
        if (char.IsWhiteSpace(body[^1]) && !char.IsWhiteSpace(body[0])) return false;
        if (!IsCurrencyOpener(s, open)) return true;
        var following = close + 1 < s.Length ? s[close + 1] : '\0';
        return !IsCurrencyOpener(s, close) && !OpensCompleteInline(s, close) && IsLikelyNumericMath(body, following);
    }
}
