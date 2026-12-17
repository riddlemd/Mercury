using Mercury.Core;

namespace Mercury.Tests;

public class AppInfoTests
{
    [Fact]
    public void Given_the_core_assembly_When_reading_the_version_Then_it_has_three_parts()
    {
        // Given / When
        var version = AppInfo.Version;

        // Then
        Assert.Equal(3, version.Split('.').Length);
    }
}
