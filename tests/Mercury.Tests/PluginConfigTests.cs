using Mercury.Core.Plugin;

namespace Mercury.Tests;

public class PluginConfigTests
{
    [Fact]
    public void Given_the_key_in_a_block_list_with_comments_between_When_read_Then_it_is_on()
    {
        // Given
        var yaml = "model: x\nplugins:\n  # a comment\n  clone_timeout_seconds: 300\n\n# =====\n# Model\n# =====\n  enabled:\n    - google\n    - mercury\n  disabled: []\n  entries:\n    a: 1\nother: 2\n";

        // When
        var on = PluginConfig.IsOn(yaml, "mercury");

        // Then
        Assert.True(on);
    }

    [Fact]
    public void Given_windows_line_endings_and_quoted_entries_When_read_Then_it_is_on()
    {
        // Given
        var yaml = "plugins:\r\n  enabled:\r\n  - \"google\"\r\n  - 'mercury'  # ours\r\n";

        // When / Then
        Assert.True(PluginConfig.IsOn(yaml, "mercury"));
    }

    [Fact]
    public void Given_a_flow_list_When_read_Then_it_is_on()
    {
        // Given
        var yaml = "plugins:\n  enabled: [google, \"mercury\"]\n  disabled: []\n";

        // When / Then
        Assert.True(PluginConfig.IsOn(yaml, "mercury"));
    }

    [Fact]
    public void Given_an_enabled_list_without_the_key_When_read_Then_it_is_off()
    {
        // Given
        var yaml = "plugins:\n  enabled:\n    - google\n    - mercury-extra\n";

        // When / Then
        Assert.False(PluginConfig.IsOn(yaml, "mercury"));
    }

    [Fact]
    public void Given_a_blank_line_and_a_comment_inside_the_list_When_read_Then_it_is_on()
    {
        // Given
        var yaml = "plugins:\n  enabled:\n    - google\n      # note\n\n    - mercury\n";

        // When / Then
        Assert.True(PluginConfig.IsOn(yaml, "mercury"));
    }

    [Fact]
    public void Given_an_entry_with_mismatched_quotes_When_read_Then_it_is_not_taken_for_the_key()
    {
        // Given
        var yaml = "plugins:\n  enabled:\n    - \"mercury'\n";

        // When / Then
        Assert.False(PluginConfig.IsOn(yaml, "mercury"));
    }

    [Fact]
    public void Given_the_key_in_both_lists_When_read_Then_the_disable_wins()
    {
        // Given
        var yaml = "plugins:\n  enabled:\n    - mercury\n  disabled:\n    - mercury\n";

        // When / Then
        Assert.False(PluginConfig.IsOn(yaml, "mercury"));
    }

    [Fact]
    public void Given_an_enabled_key_of_another_section_When_read_Then_it_is_unknown()
    {
        // Given
        var yaml = "plugins:\n  clone_timeout_seconds: 300\ntts:\n  enabled:\n    - mercury\n";

        // When / Then
        Assert.Null(PluginConfig.IsOn(yaml, "mercury"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("model: x\n")]
    [InlineData("plugins:\n  enabled: *shared\n")]
    [InlineData("plugins:\n  enabled:\n    - mercury\nplugins:\n  enabled: []\n")]
    [InlineData("plugins: {enabled: [mercury]}\n")]
    [InlineData("plugins: &p\n  enabled:\n    - mercury\n")]
    [InlineData("plugins:\n  enabled:\n    - mercury\n  enabled: []\n")]
    [InlineData("plugins:\n  enabled: [mercury]\n  disabled: [mercury]\n  disabled: []\n")]
    [InlineData("plugins:\n  enabled: [mercury\n")]
    [InlineData("plugins:\n  enabled:\n    - *x\n    - mercury\n")]
    [InlineData("plugins:\n  enabled:\n    - mercury\n    foo: bar\n")]
    public void Given_a_config_the_reader_cannot_be_sure_of_When_read_Then_it_is_unknown(string yaml)
    {
        // Given (the yaml)

        // When
        var on = PluginConfig.IsOn(yaml, "mercury");

        // Then
        Assert.Null(on);
    }

    [Fact]
    public void Given_no_config_When_read_Then_it_is_unknown()
    {
        // Given / When / Then
        Assert.Null(PluginConfig.IsOn(null, "mercury"));
    }
}
