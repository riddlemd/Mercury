using Mercury.Core.Shell;

namespace Mercury.Tests;

public class WindowFillTests
{
    private static readonly WindowRect Primary = new(0, 25, 1470, 897);
    private static readonly WindowRect Left = new(-1280, 100, 1280, 720);

    [Fact]
    public void Given_a_window_closed_full_screen_When_saved_and_read_back_Then_full_screen_comes_back()
    {
        // Given
        var state = new WindowState(0, 34, 1465, 917, true, FullScreen: true);

        // When
        var back = WindowStateFile.Parse(WindowStateFile.Serialize(state, null));

        // Then
        Assert.Equal(state, back);
    }

    [Fact]
    public void Given_a_file_written_before_full_screen_was_kept_When_parsed_Then_it_is_not_full_screen()
    {
        // When
        var state = WindowStateFile.Parse("""{"x":0,"y":34,"width":1465,"height":917,"maximized":true}""");

        // Then
        Assert.False(state!.FullScreen);
    }

    [Fact]
    public void Given_a_full_screen_window_When_captured_Then_full_screen_is_saved_with_its_normal_bounds()
    {
        // When
        var state = WindowCapture.From(new WindowRect(10, 20, 1000, 700), maximized: false, minimized: false, fullScreen: true);

        // Then
        Assert.Equal(new WindowState(10, 20, 1000, 700, false, FullScreen: true), state);
    }

    [Fact]
    public void Given_a_maximized_window_When_placed_Then_it_fills_the_work_area_of_its_display_not_its_saved_size()
    {
        // When
        var p = WindowPlacer.Resolve(new WindowState(0, 34, 1465, 917, true), [Primary]);

        // Then
        Assert.Equal(Primary, p.Fill);
        Assert.True(p.Maximized);
    }

    [Fact]
    public void Given_a_maximized_window_on_a_secondary_display_When_placed_Then_it_fills_that_display()
    {
        // When
        var p = WindowPlacer.Resolve(new WindowState(-1200, 150, 1000, 600, true), [Primary, Left]);

        // Then
        Assert.Equal(Left, p.Fill);
    }

    [Fact]
    public void Given_a_full_screen_window_When_placed_Then_it_fills_its_display_and_asks_for_full_screen()
    {
        // When
        var p = WindowPlacer.Resolve(new WindowState(100, 120, 1000, 700, false, FullScreen: true), [Primary]);

        // Then
        Assert.True(p.FullScreen);
        Assert.Equal(Primary, p.Fill);
    }

    [Fact]
    public void Given_a_normal_window_When_placed_Then_nothing_is_filled()
    {
        // When
        var p = WindowPlacer.Resolve(new WindowState(100, 120, 1000, 700, false), [Primary]);

        // Then
        Assert.Null(p.Fill);
        Assert.False(p.FullScreen);
    }
}
