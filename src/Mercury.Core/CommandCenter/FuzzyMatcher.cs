namespace Mercury.Core.CommandCenter;

/// <summary>A typed query, lower-cased and split into words once, so scoring hundreds of rows allocates nothing per row.</summary>
public sealed record FuzzyQuery(string Needle, string[] Terms)
{
    public static readonly FuzzyQuery Empty = new("", []);

    public bool IsEmpty => Terms.Length == 0;

    public static FuzzyQuery Parse(string? text)
    {
        var needle = string.Join(' ', (text ?? "").ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return needle.Length == 0 ? Empty : new FuzzyQuery(needle, needle.Split(' '));
    }
}

/// <summary>
/// Ranks a row for a typed query the way Hermes desktop's palette does (<c>command-palette/index.tsx</c> <c>scoreItem</c>):
/// every typed word must match the label or its keywords, and the grade rewards the visible label (exact, prefix, whole
/// word, word prefix, substring, scattered words) over keyword-only matches. Below those, words typed as a loose
/// abbreviation of the label ("nc" for "New chat") still match, so a near-miss finds its row. 0 is no match.
/// </summary>
public static class FuzzyMatcher
{
    public const double Exact = 1, Prefix = 0.9, WholeWord = 0.85, WordPrefix = 0.8, EveryWordPrefix = 0.75,
        Substring = 0.7, ScatteredWords = 0.6, KeywordOnly = 0.4, LooseLow = 0.2, LooseHigh = 0.35;

    /// <summary>The score for <paramref name="query"/> against already lower-cased <paramref name="label"/> and <paramref name="keywords"/>.</summary>
    public static double Score(FuzzyQuery query, string label, string keywords)
    {
        if (query.IsEmpty) return 0;
        var inKeywordsOnly = false;
        var loose = 0.0;
        foreach (var term in query.Terms)
        {
            if (label.Contains(term, StringComparison.Ordinal)) continue;
            if (keywords.Contains(term, StringComparison.Ordinal)) { inKeywordsOnly = true; continue; }
            var tight = LooseFit(term, label);
            if (tight == 0) return 0;
            loose = Math.Max(loose, tight);
        }
        if (loose > 0) return LooseLow + (LooseHigh - LooseLow) * loose;
        if (label == query.Needle) return Exact;
        if (label.StartsWith(query.Needle, StringComparison.Ordinal)) return Prefix;
        // A word only the keywords hold means the label can't be the needle: the weakest, generic-row signal.
        if (inKeywordsOnly) return KeywordOnly;
        if (HasWord(label, w => w == query.Needle)) return WholeWord;
        if (HasWord(label, w => w.StartsWith(query.Needle, StringComparison.Ordinal))) return WordPrefix;
        if (label.Contains(query.Needle, StringComparison.Ordinal)) return Substring;
        return query.Terms.Length > 1 && EachTermStartsAWord(label, query.Terms) ? EveryWordPrefix : ScatteredWords;
    }

    /// <summary>Convenience for tests and one-offs: parses and lower-cases for you.</summary>
    public static double Score(string query, string label, string? keywords = null) =>
        Score(FuzzyQuery.Parse(query), label.ToLowerInvariant(), (keywords ?? "").ToLowerInvariant());

    private static bool HasWord(string label, Func<string, bool> test)
    {
        var start = -1;
        for (var i = 0; i <= label.Length; i++)
        {
            var inWord = i < label.Length && char.IsLetterOrDigit(label[i]);
            if (inWord && start < 0) start = i;
            else if (!inWord && start >= 0)
            {
                if (test(label[start..i])) return true;
                start = -1;
            }
        }
        return false;
    }

    private static bool EachTermStartsAWord(string label, string[] terms)
    {
        foreach (var term in terms)
            if (!HasWord(label, w => w.StartsWith(term, StringComparison.Ordinal))) return false;
        return true;
    }

    /// <summary>How tightly <paramref name="term"/>'s letters run through <paramref name="label"/> in order, 0 (not at all) to 1; the
    /// first letter must open a word (a single letter that opens one is a substring, found earlier).</summary>
    internal static double LooseFit(string term, string label)
    {
        for (var start = 0; start < label.Length; start++)
        {
            if (label[start] != term[0] || (start > 0 && char.IsLetterOrDigit(label[start - 1]))) continue;
            var at = start;
            var matched = 1;
            for (var i = start + 1; i < label.Length && matched < term.Length; i++)
                if (label[i] == term[matched]) { matched++; at = i; }
            if (matched == term.Length) return (double)term.Length / (at - start + 1);
        }
        return 0;
    }

    /// <summary>The runs of <paramref name="text"/> a query's words match, as (start, length), for bolding; none for a loose match.</summary>
    public static IReadOnlyList<(int Start, int Length)> Spans(FuzzyQuery query, string text)
    {
        var spans = new List<(int Start, int Length)>();
        if (query.IsEmpty) return spans;
        foreach (var term in query.Terms)
        {
            var at = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
            if (at >= 0) spans.Add((at, term.Length));
        }
        spans.Sort();
        var merged = new List<(int Start, int Length)>();
        foreach (var s in spans)
        {
            if (merged.Count > 0 && s.Start <= merged[^1].Start + merged[^1].Length)
            {
                var last = merged[^1];
                merged[^1] = (last.Start, Math.Max(last.Length, s.Start + s.Length - last.Start));
            }
            else merged.Add(s);
        }
        return merged;
    }
}
