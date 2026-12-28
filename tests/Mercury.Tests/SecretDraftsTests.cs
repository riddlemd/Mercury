using Mercury.Core.Settings;
using Xunit;

namespace Mercury.Tests;

public sealed class SecretDraftsTests
{
    [Fact]
    public void Given_a_cleared_field_When_the_save_is_refused_Then_the_typed_secret_returns()
    {
        // Given
        var current = "";
        // When
        var shown = SecretDrafts.Restore(current, "sk-typed");
        // Then
        Assert.Equal("sk-typed", shown);
    }

    [Fact]
    public void Given_new_typing_since_the_save_started_When_the_save_is_refused_Then_the_new_typing_stays()
    {
        // Given
        var current = "sk-newer";
        // When
        var shown = SecretDrafts.Restore(current, "sk-typed");
        // Then
        Assert.Equal("sk-newer", shown);
    }

    [Fact]
    public void Given_cleared_fields_When_the_save_is_refused_Then_each_typed_value_returns()
    {
        // Given
        var current = new Dictionary<string, string>();
        var typed = new Dictionary<string, string> { ["A_KEY"] = "one", ["B_KEY"] = "two" };
        // When
        SecretDrafts.Restore(current, typed);
        // Then
        Assert.Equal("one", current["A_KEY"]);
        Assert.Equal("two", current["B_KEY"]);
    }

    [Fact]
    public void Given_a_field_typed_again_When_the_save_is_refused_Then_that_field_keeps_the_new_text()
    {
        // Given
        var current = new Dictionary<string, string> { ["A_KEY"] = "newer" };
        var typed = new Dictionary<string, string> { ["A_KEY"] = "one" };
        // When
        SecretDrafts.Restore(current, typed);
        // Then
        Assert.Equal("newer", current["A_KEY"]);
    }

    [Fact]
    public void Given_a_field_blanked_by_the_person_When_the_save_is_refused_Then_the_typed_value_returns()
    {
        // Given
        var current = new Dictionary<string, string> { ["A_KEY"] = "" };
        var typed = new Dictionary<string, string> { ["A_KEY"] = "one" };
        // When
        SecretDrafts.Restore(current, typed);
        // Then
        Assert.Equal("one", current["A_KEY"]);
    }
}
