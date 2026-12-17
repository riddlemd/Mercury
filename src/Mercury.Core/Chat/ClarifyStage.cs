using System.Text.Json;

namespace Mercury.Core.Chat;

/// <summary>
/// One question's staged answer on a question card, as the reference client keeps it: picks and typed text wait
/// until Confirm. A single-select's pick and its "Other" text are alternatives (choosing one keeps the other's text
/// aside); a multi-select's typed text is one more answer beside its picks.
/// </summary>
public sealed class ClarifyStage
{
    private readonly List<string> _choices = [];

    public IReadOnlyList<string> Choices => _choices;
    public string Draft { get; private set; } = "";

    /// <summary>A single-select's answer is the typed text, not a pick.</summary>
    public bool Other { get; private set; }

    public bool IsPicked(string choice) => _choices.Contains(choice);

    public void Pick(PromptQuestion question, string choice)
    {
        if (question.MultiSelect)
        {
            if (!_choices.Remove(choice)) _choices.Add(choice);
            return;
        }
        _choices.Clear();
        _choices.Add(choice);
        Other = false;
    }

    /// <summary>Typing makes a single-select's answer the text (its pick is dropped, the text kept).</summary>
    public void Type(PromptQuestion question, string text)
    {
        Draft = text;
        if (!question.MultiSelect && text.Trim().Length > 0)
        {
            _choices.Clear();
            Other = true;
        }
    }

    /// <summary>What is sent for the question, or null when nothing is staged: a single choice or the typed text;
    /// for a multi-select, a JSON list of the picks plus any typed text.</summary>
    public string? Answer(PromptQuestion question)
    {
        var draft = Draft.Trim();
        if (question.MultiSelect)
        {
            string[] combined = [.. _choices.Select(c => PendingPrompt.SplitRecommended(c).Text), .. draft.Length > 0 ? [draft] : Array.Empty<string>()];
            return combined.Length > 0 ? JsonSerializer.Serialize(combined) : null;
        }
        if (_choices.Count > 0) return PendingPrompt.SplitRecommended(_choices[0]).Text;
        return draft.Length > 0 ? draft : null;
    }
}
