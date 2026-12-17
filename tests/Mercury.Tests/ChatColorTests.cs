using Mercury.Core.Shell;
using Mercury.Core.Tabs;

namespace Mercury.Tests;

public class ChatColorTests
{
    private static readonly SessionRef Local = new("default", "s1");
    private static readonly SessionRef Remote = new("default", "s1", "studio");

    [Fact]
    public void Given_the_swatches_When_listed_Then_there_are_twelve_every_thirty_degrees()
    {
        // Given / When / Then
        Assert.Equal(12, ShellLayout.Swatches.Count);
        Assert.Equal("hsl(0 68% 58%)", ShellLayout.Swatches[0]);
        Assert.Equal("hsl(330 68% 58%)", ShellLayout.Swatches[^1]);
    }

    [Fact]
    public void Given_a_colour_picked_for_a_chat_When_read_Then_only_that_chat_on_that_machine_has_it()
    {
        // Given
        var layout = new ShellLayout().WithSessionColor(Local, "hsl(30 68% 58%)");

        // When / Then
        Assert.Equal("hsl(30 68% 58%)", layout.ColorOf(Local));
        Assert.Null(layout.ColorOf(Remote));
        Assert.Null(layout.ColorOf(new SessionRef("default", "s2")));
        Assert.Null(layout.ColorOf(null));
    }

    [Fact]
    public void Given_a_coloured_chat_When_cleared_or_repicked_Then_it_follows()
    {
        // Given
        var layout = new ShellLayout().WithSessionColor(Remote, "a");

        // When
        var repicked = layout.WithSessionColor(Remote, "b");
        var cleared = repicked.WithSessionColor(Remote, null);

        // Then
        Assert.Equal("b", repicked.ColorOf(Remote));
        Assert.Null(cleared.ColorOf(Remote));
        Assert.Empty(cleared.SessionColors);
    }

    [Fact]
    public void Given_a_coloured_chat_When_the_app_restarts_Then_its_colour_comes_back()
    {
        // Given
        var path = Path.Combine(Path.GetTempPath(), $"mercury-layout-{Guid.NewGuid():N}.json");
        try
        {
            new ShellLayoutStore(path).Update(l => l.WithSessionColor(Remote, "hsl(90 68% 58%)"));

            // When
            var reloaded = new ShellLayoutStore(path);

            // Then
            Assert.Equal("hsl(90 68% 58%)", reloaded.Layout.ColorOf(Remote));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
