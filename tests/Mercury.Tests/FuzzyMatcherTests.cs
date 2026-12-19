using Mercury.Core.CommandCenter;

namespace Mercury.Tests;

public class FuzzyMatcherTests
{
    [Fact]
    public void Given_labels_of_every_grade_When_scoring_one_word_Then_exact_beats_prefix_beats_word_beats_word_prefix_beats_substring()
    {
        // Given
        var query = "tools";

        // When
        var exact = FuzzyMatcher.Score(query, "Tools");
        var prefix = FuzzyMatcher.Score(query, "Tools and more");
        var word = FuzzyMatcher.Score(query, "Manage tools");
        var wordPrefix = FuzzyMatcher.Score(query, "Manage toolsets");
        var substring = FuzzyMatcher.Score(query, "Rotoolsx");

        // Then
        Assert.True(exact > prefix && prefix > word && word > wordPrefix && wordPrefix > substring && substring > 0,
            $"{exact} {prefix} {word} {wordPrefix} {substring}");
    }

    [Fact]
    public void Given_two_words_When_one_is_missing_from_label_and_keywords_Then_the_row_does_not_match()
    {
        // Given
        var label = "Fix login bug";

        // When
        var both = FuzzyMatcher.Score("login bug", label);
        var oneMissing = FuzzyMatcher.Score("login zebra", label);

        // Then
        Assert.True(both > 0);
        Assert.Equal(0, oneMissing);
    }

    [Fact]
    public void Given_a_word_only_the_keywords_hold_When_scoring_Then_it_matches_but_below_any_label_match()
    {
        // Given
        var keywordOnly = FuzzyMatcher.Score("matrix", "Room thread", "bot1 matrix #agents");

        // When
        var inLabel = FuzzyMatcher.Score("matrix", "Matrix room");

        // Then
        Assert.Equal(FuzzyMatcher.KeywordOnly, keywordOnly);
        Assert.True(inLabel > keywordOnly);
    }

    [Fact]
    public void Given_an_abbreviation_of_the_label_When_scoring_Then_it_matches_below_every_literal_match()
    {
        // Given
        var loose = FuzzyMatcher.Score("nc", "New chat");

        // When
        var scattered = FuzzyMatcher.Score("new chat", "chat about the new thing");

        // Then
        Assert.InRange(loose, FuzzyMatcher.LooseLow, FuzzyMatcher.LooseHigh);
        Assert.True(scattered > loose);
    }

    [Fact]
    public void Given_a_single_letter_or_letters_that_do_not_open_a_word_When_scoring_Then_no_loose_match()
    {
        // Given / When
        var one = FuzzyMatcher.Score("z", "New chat");
        var midWord = FuzzyMatcher.Score("ht", "New chat");

        // Then
        Assert.Equal(0, one);
        Assert.Equal(0, midWord);
    }

    [Fact]
    public void Given_a_query_with_extra_spaces_and_capitals_When_scoring_Then_it_matches_like_the_clean_one()
    {
        // Given / When
        var messy = FuzzyMatcher.Score("  FIX   Bug ", "Fix login bug");

        // Then
        Assert.Equal(FuzzyMatcher.Score("fix bug", "Fix login bug"), messy);
    }

    [Fact]
    public void Given_overlapping_words_When_asking_for_spans_Then_they_merge_into_runs_to_bold()
    {
        // Given
        var query = FuzzyQuery.Parse("log login bug");

        // When
        var spans = FuzzyMatcher.Spans(query, "Fix login bug");

        // Then
        Assert.Equal([(4, 5), (10, 3)], spans);
    }

    [Fact]
    public void Given_two_words_that_each_start_a_word_When_scoring_Then_they_beat_words_scattered_inside_words()
    {
        // Given / When
        var wordStarts = FuzzyMatcher.Score("lo bu", "login bug");
        var scattered = FuzzyMatcher.Score("lo bu", "alog abug");

        // Then
        Assert.Equal(FuzzyMatcher.EveryWordPrefix, wordStarts);
        Assert.Equal(FuzzyMatcher.ScatteredWords, scattered);
    }
}
