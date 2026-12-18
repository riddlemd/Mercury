using Mercury.Core;
using Xunit;

namespace Mercury.Tests;

public class AppPathsTests
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"mercury-test-{Guid.NewGuid()}");

    public AppPathsTests() => Directory.CreateDirectory(_tempDir);

    // Given_When_Then: Test resolution order and behavior

    [Fact]
    public void Given_NullArgument_When_ResolvingDataFolder_Then_ReturnDefaultPath()
    {
        // Given: no argument, no env var
        var original = Environment.GetEnvironmentVariable("MERCURY_DATA_DIR");
        try
        {
            Environment.SetEnvironmentVariable("MERCURY_DATA_DIR", null);

            // When
            var path = AppPaths.ResolveDataFolder(null);

            // Then: should return the default ~/Library/Application Support/Mercury
            Assert.Equal(AppPaths.DefaultDataFolder, path);
            Assert.True(Path.IsPathFullyQualified(path));
        }
        finally
        {
            Environment.SetEnvironmentVariable("MERCURY_DATA_DIR", original);
        }
    }

    [Fact]
    public void Given_DataDirArgument_When_ResolvingDataFolder_Then_ReturnArgument()
    {
        // Given: an explicit --data-dir argument
        var tempDataDir = Path.Combine(_tempDir, "custom-data");
        var original = Environment.GetEnvironmentVariable("MERCURY_DATA_DIR");
        try
        {
            Environment.SetEnvironmentVariable("MERCURY_DATA_DIR", null);

            // When
            var path = AppPaths.ResolveDataFolder(tempDataDir);

            // Then: should return the full path of the argument, not default or env var
            Assert.Equal(Path.GetFullPath(tempDataDir), path);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MERCURY_DATA_DIR", original);
        }
    }

    [Fact]
    public void Given_EnvironmentVariable_When_ResolvingDataFolder_Then_ReturnEnvVar()
    {
        // Given: MERCURY_DATA_DIR set, no argument
        var tempEnvDir = Path.Combine(_tempDir, "env-data");
        var original = Environment.GetEnvironmentVariable("MERCURY_DATA_DIR");
        try
        {
            Environment.SetEnvironmentVariable("MERCURY_DATA_DIR", tempEnvDir);

            // When
            var path = AppPaths.ResolveDataFolder(null);

            // Then: should return the full path of the env var
            Assert.Equal(Path.GetFullPath(tempEnvDir), path);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MERCURY_DATA_DIR", original);
        }
    }

    [Fact]
    public void Given_BothArgumentAndEnv_When_ResolvingDataFolder_Then_ArgumentWins()
    {
        // Given: both --data-dir and MERCURY_DATA_DIR set
        var tempDataDir = Path.Combine(_tempDir, "custom-data");
        var tempEnvDir = Path.Combine(_tempDir, "env-data");
        var original = Environment.GetEnvironmentVariable("MERCURY_DATA_DIR");
        try
        {
            Environment.SetEnvironmentVariable("MERCURY_DATA_DIR", tempEnvDir);

            // When
            var path = AppPaths.ResolveDataFolder(tempDataDir);

            // Then: argument should take precedence
            Assert.Equal(Path.GetFullPath(tempDataDir), path);
            Assert.NotEqual(Path.GetFullPath(tempEnvDir), path);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MERCURY_DATA_DIR", original);
        }
    }

    [Fact]
    public void Given_RelativePath_When_ResolvingDataFolder_Then_ReturnFullPath()
    {
        // Given: a relative path argument
        var original = Environment.GetEnvironmentVariable("MERCURY_DATA_DIR");
        try
        {
            Environment.SetEnvironmentVariable("MERCURY_DATA_DIR", null);

            // When
            var path = AppPaths.ResolveDataFolder("./local/data");

            // Then: should return absolute path
            Assert.True(Path.IsPathFullyQualified(path));
            Assert.True(path.Contains("local") && (path.EndsWith("data") || path.Contains("data" + Path.DirectorySeparatorChar)));
        }
        finally
        {
            Environment.SetEnvironmentVariable("MERCURY_DATA_DIR", original);
        }
    }

    [Fact]
    public void Given_DataFolder_When_ResolvingTabsPath_Then_ReturnJsonInFolder()
    {
        // Given: a data folder
        var dataFolder = Path.Combine(_tempDir, "data");

        // When
        var tabsPath = AppPaths.TabsPath(dataFolder);

        // Then: should end with /tabs.json and be in that folder
        Assert.EndsWith("tabs.json", tabsPath);
        Assert.StartsWith(Path.GetFullPath(dataFolder), tabsPath);
    }

    [Fact]
    public void Given_DataFolder_When_ResolvingLayoutPath_Then_ReturnJsonInFolder()
    {
        // Given: a data folder
        var dataFolder = Path.Combine(_tempDir, "data");

        // When
        var layoutPath = AppPaths.LayoutPath(dataFolder);

        // Then: should end with /layout.json and be in that folder
        Assert.EndsWith("layout.json", layoutPath);
        Assert.StartsWith(Path.GetFullPath(dataFolder), layoutPath);
    }

    [Fact]
    public void Given_DataFolder_When_ResolvingEndpointCachePath_Then_ReturnJsonInFolder()
    {
        // Given: a data folder
        var dataFolder = Path.Combine(_tempDir, "data");

        // When
        var cachePath = AppPaths.EndpointCachePath(dataFolder);

        // Then: should end with /gateway-endpoints.json and be in that folder
        Assert.EndsWith("gateway-endpoints.json", cachePath);
        Assert.StartsWith(Path.GetFullPath(dataFolder), cachePath);
    }

    [Fact]
    public void Given_DataFolder_When_ResolvingGatewaysPath_Then_ReturnJsonInFolder()
    {
        // Given: a data folder
        var dataFolder = Path.Combine(_tempDir, "data");

        // When
        var gatewaysPath = AppPaths.GatewaysPath(dataFolder);

        // Then: should end with /gateways.json and be in that folder
        Assert.EndsWith("gateways.json", gatewaysPath);
        Assert.StartsWith(Path.GetFullPath(dataFolder), gatewaysPath);
    }

    [Fact]
    public void Given_NullArgument_When_ResolvingTabsPath_Then_ReturnDefaultLocationPath()
    {
        // Given: null argument (use default)
        var original = Environment.GetEnvironmentVariable("MERCURY_DATA_DIR");
        try
        {
            Environment.SetEnvironmentVariable("MERCURY_DATA_DIR", null);

            // When
            var path = AppPaths.TabsPath(null);

            // Then: should use default location
            Assert.Equal(Path.Combine(AppPaths.DefaultDataFolder, "tabs.json"), path);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MERCURY_DATA_DIR", original);
        }
    }

    [Fact]
    public void Given_MultiplePathResolutions_When_UsingDifferentFolders_Then_AllPathsAreDifferent()
    {
        // Given: two different data folders
        var folder1 = Path.Combine(_tempDir, "data1");
        var folder2 = Path.Combine(_tempDir, "data2");

        // When: resolve paths for different folders
        var tabs1 = AppPaths.TabsPath(folder1);
        var tabs2 = AppPaths.TabsPath(folder2);
        var layout1 = AppPaths.LayoutPath(folder1);
        var layout2 = AppPaths.LayoutPath(folder2);

        // Then: paths should be different
        Assert.NotEqual(tabs1, tabs2);
        Assert.NotEqual(layout1, layout2);
        Assert.StartsWith(Path.GetFullPath(folder1), tabs1);
        Assert.StartsWith(Path.GetFullPath(folder2), tabs2);
    }

    [Fact]
    public void Given_SourceEndpointCache_When_Seeding_Then_TargetGetsACopyAndSourceIsUntouched()
    {
        var source = Path.Combine(_tempDir, "src"); var target = Path.Combine(_tempDir, "dst");
        Directory.CreateDirectory(source);
        var file = Path.Combine(source, "gateway-endpoints.json");
        File.WriteAllText(file, "{\"\":{\"x\":1}}");
        var stamp = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(file, stamp);

        var copied = AppPaths.SeedEndpointCache(target, source);

        Assert.True(copied);
        Assert.Equal("{\"\":{\"x\":1}}", File.ReadAllText(Path.Combine(target, "gateway-endpoints.json")));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(file));
    }

    [Fact]
    public void Given_TargetAlreadyHasACache_When_Seeding_Then_ItIsKept()
    {
        var source = Path.Combine(_tempDir, "src2"); var target = Path.Combine(_tempDir, "dst2");
        Directory.CreateDirectory(source); Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(source, "gateway-endpoints.json"), "new");
        File.WriteAllText(Path.Combine(target, "gateway-endpoints.json"), "mine");

        var copied = AppPaths.SeedEndpointCache(target, source);

        Assert.False(copied);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(target, "gateway-endpoints.json")));
    }

    [Fact]
    public void Given_NoSourceCache_When_Seeding_Then_NothingIsCreated()
    {
        var source = Path.Combine(_tempDir, "src3"); var target = Path.Combine(_tempDir, "dst3");
        Directory.CreateDirectory(source);

        var copied = AppPaths.SeedEndpointCache(target, source);

        Assert.False(copied);
        Assert.False(Directory.Exists(target));
    }

    [Fact]
    public void Given_EphemeralDataDir_When_ResolvingPaths_Then_PathsDoNotConflictWithDefault()
    {
        // Given: an ephemeral (temp) data dir
        var original = Environment.GetEnvironmentVariable("MERCURY_DATA_DIR");
        try
        {
            Environment.SetEnvironmentVariable("MERCURY_DATA_DIR", null);
            var ephemeralDir = Path.Combine(Path.GetTempPath(), $"mercury-ephemeral-{Environment.ProcessId}");

            // When: resolve paths in ephemeral dir
            var ephemeralTabsPath = AppPaths.TabsPath(ephemeralDir);
            var defaultTabsPath = AppPaths.TabsPath(null);

            // Then: paths should be different
            Assert.NotEqual(ephemeralTabsPath, defaultTabsPath);
            Assert.StartsWith(ephemeralDir, ephemeralTabsPath);
            Assert.False(defaultTabsPath.StartsWith(ephemeralDir));
        }
        finally
        {
            Environment.SetEnvironmentVariable("MERCURY_DATA_DIR", original);
        }
    }
}
