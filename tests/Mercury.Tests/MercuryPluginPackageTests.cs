using Mercury.Core.Groups.Store;
using Mercury.Core.Plugin;

namespace Mercury.Tests;

public class MercuryPluginPackageTests
{
    [Fact]
    public void Given_the_embedded_plugin_When_its_version_is_read_Then_the_manifest_and_the_module_agree_and_it_is_the_collab_tool_release()
    {
        // Given
        var module = MercuryPluginPackage.Files.Single(f => f.Name == "__init__.py").Text;
        // When
        var inModule = System.Text.RegularExpressions.Regex.Match(module, "^VERSION = \"([^\"]+)\"", System.Text.RegularExpressions.RegexOptions.Multiline).Groups[1].Value;
        // Then
        Assert.Equal(MercuryPluginPackage.Version, inModule);
        Assert.Equal("0.7.4", inModule);
    }

    [Fact]
    public void Given_the_embedded_plugin_When_its_files_are_listed_Then_the_runtime_files_ship_and_no_tests()
    {
        // Given / When
        var names = MercuryPluginPackage.Files.Select(f => f.Name).ToList();
        // Then
        Assert.Equal(["plugin.yaml", "__init__.py", "rules.py", "board.py", "agent_message.py", "reply_keeper.py", "collab.py", "request_watcher.py", "identity.py", "rules_notice.py", "claims.py", "serve_keeper.py", "serve_refresh.py"], names);
        Assert.All(MercuryPluginPackage.Files, f => Assert.False(string.IsNullOrWhiteSpace(f.Text)));
    }

    [Fact]
    public void Given_the_embedded_manifest_When_its_version_is_read_Then_it_matches_the_modules_version()
    {
        // Given
        var init = MercuryPluginPackage.Files.Single(f => f.Name == "__init__.py").Text;
        // When
        var version = MercuryPluginPackage.Version;
        // Then
        Assert.Matches(@"^\d+\.\d+\.\d+$", version);
        Assert.Contains($"VERSION = \"{version}\"", init);
    }

    [Theory]
    [InlineData("name: mercury\nversion: \"0.2.0\"\n", "0.2.0")]
    [InlineData("name: mercury\nversion: 0.3.1\n", "0.3.1")]
    [InlineData("name: mercury\nversion: '1.0.0'  # pinned\n", "1.0.0")]
    [InlineData("name: mercury\r\nversion: \"0.4.0\"\r\n", "0.4.0")]
    [InlineData("name: mercury\n", null)]
    [InlineData("name: mercury\nversion: \"\"\n", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Given_a_manifest_When_its_version_is_read_Then_the_value_comes_back_unquoted(string? yaml, string? expected)
    {
        // Given / When
        var version = PluginManifest.Version(yaml);
        // Then
        Assert.Equal(expected, version);
    }

    [Theory]
    [InlineData("0.1.0", "0.1.0", 0)]
    [InlineData("0.1.0", "0.2.0", -1)]
    [InlineData("0.10.0", "0.9.0", 1)]
    [InlineData("1.0", "1.0.0", 0)]
    [InlineData("1.0.1", "1.0", 1)]
    [InlineData("abc", "0.0.1", -1)]
    [InlineData("x", "0", -1)]
    public void Given_two_versions_When_compared_Then_numbers_compare_part_by_part(string a, string b, int expected)
    {
        // Given / When
        var result = Math.Sign(PluginManifest.Compare(a, b));
        // Then
        Assert.Equal(expected, result);
    }

    [Fact]
    public void Given_a_mac_and_a_windows_profile_home_When_the_plugin_folder_is_built_Then_each_uses_its_own_separator()
    {
        // Given / When / Then
        Assert.Equal("/u/.hermes/profiles/scribe/plugins/mercury", PluginPaths.Dir("/u/.hermes/profiles/scribe"));
        Assert.Equal(@"C:\h\hermes\plugins\mercury\plugin.yaml", PluginPaths.File(@"C:\h\hermes", "plugin.yaml"));
        Assert.Equal('\\', StorePaths.Separator(PluginPaths.Dir(@"C:\h\hermes")));
    }
}
