using Mercury.Core.Shell;

namespace Mercury.Tests;

public class LibrarySectionTests
{
    [Fact]
    public void Given_the_sections_When_numbering_Then_Library_comes_last_and_the_saved_numbers_hold()
    {
        // Given / When / Then
        Assert.Equal(4, (int)ShellSection.Settings);
        Assert.Equal(5, (int)ShellSection.Library);
    }

    [Fact]
    public void Given_a_layout_saved_with_the_Library_open_When_loading_Then_it_opens_on_the_Library()
    {
        // Given
        var path = Path.Combine(Path.GetTempPath(), $"mercury-layout-{Guid.NewGuid():N}.json");
        try
        {
            new ShellLayoutStore(path).Update(l => l with { Section = ShellSection.Library });

            // When
            var loaded = new ShellLayoutStore(path);

            // Then
            Assert.Equal(ShellSection.Library, loaded.Layout.Section);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Given_a_layout_file_from_before_the_Library_When_loading_Then_its_section_is_kept()
    {
        // Given
        var path = Path.Combine(Path.GetTempPath(), $"mercury-layout-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """{"Section":1,"ChatsWidth":300}""");

            // When
            var loaded = new ShellLayoutStore(path);

            // Then
            Assert.Equal(ShellSection.Agents, loaded.Layout.Section);
            Assert.Equal(300, loaded.Layout.ChatsWidth);
        }
        finally { File.Delete(path); }
    }
}
