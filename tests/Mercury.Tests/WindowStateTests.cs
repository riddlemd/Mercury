using Mercury.Core.Shell;

namespace Mercury.Tests;

public class WindowStateFileTests
{
    [Fact]
    public void Given_a_saved_window_When_serialised_and_parsed_Then_it_comes_back_the_same()
    {
        // Given
        var state = new WindowState(-1500, 40, 1000, 700, true);

        // When
        var back = WindowStateFile.Parse(WindowStateFile.Serialize(state, null));

        // Then
        Assert.Equal(state, back);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("{}")]
    [InlineData("{\"width\":1000}")]
    [InlineData("{\"width\":\"1000\",\"height\":700}")]
    public void Given_garbage_or_a_missing_size_When_parsed_Then_there_is_no_state(string? json)
    {
        // When / Then
        Assert.Null(WindowStateFile.Parse(json));
    }

    [Fact]
    public void Given_a_size_below_the_minimum_When_parsed_Then_it_is_raised_to_the_minimum()
    {
        // When
        var state = WindowStateFile.Parse("{\"width\":100,\"height\":50}");

        // Then
        Assert.Equal(WindowDefaults.MinWidth, state!.Width);
        Assert.Equal(WindowDefaults.MinHeight, state.Height);
    }

    [Fact]
    public void Given_only_one_coordinate_When_parsed_Then_the_position_is_dropped_so_the_window_centres()
    {
        // When
        var state = WindowStateFile.Parse("{\"x\":10,\"width\":1000,\"height\":700}");

        // Then
        Assert.Null(state!.X);
        Assert.Null(state.Y);
    }

    [Fact]
    public void Given_maximized_is_not_literally_true_When_parsed_Then_it_is_not_maximized()
    {
        // When
        var truthy = WindowStateFile.Parse("{\"width\":1000,\"height\":700,\"maximized\":\"true\"}");
        var one = WindowStateFile.Parse("{\"width\":1000,\"height\":700,\"maximized\":1}");

        // Then
        Assert.False(truthy!.Maximized);
        Assert.False(one!.Maximized);
    }

    [Fact]
    public void Given_fractional_bounds_When_parsed_Then_they_are_rounded()
    {
        // When
        var state = WindowStateFile.Parse("{\"x\":10.6,\"y\":20.4,\"width\":1000.5,\"height\":700.4}");

        // Then
        Assert.Equal(new WindowState(11, 20, 1001, 700, false), state);
    }

    [Fact]
    public void Given_a_size_too_large_for_a_number_When_parsed_Then_there_is_no_state()
    {
        // When / Then
        Assert.Null(WindowStateFile.Parse("{\"width\":1e999,\"height\":700}"));
    }

    [Fact]
    public void Given_a_file_with_fields_this_build_does_not_know_When_state_is_saved_over_it_Then_they_are_kept()
    {
        // Given
        var existing = "{\"width\":900,\"height\":600,\"futureFlag\":{\"a\":[1,2]},\"x\":1,\"y\":2}";

        // When
        var json = WindowStateFile.Serialize(new WindowState(5, 6, 1000, 700, true), existing);

        // Then
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        Assert.Equal("[1,2]", node["futureFlag"]!["a"]!.ToJsonString());
        Assert.Equal(new WindowState(5, 6, 1000, 700, true), WindowStateFile.Parse(json));
    }

    [Fact]
    public void Given_an_unreadable_existing_file_When_state_is_saved_over_it_Then_a_clean_file_results()
    {
        // When
        var json = WindowStateFile.Serialize(new WindowState(5, 6, 1000, 700, false), "{{{ broken");

        // Then
        Assert.Equal(new WindowState(5, 6, 1000, 700, false), WindowStateFile.Parse(json));
    }

    [Fact]
    public void Given_a_state_without_a_position_When_serialised_Then_no_position_is_written()
    {
        // When
        var json = WindowStateFile.Serialize(new WindowState(null, null, 1000, 700, false), "{\"x\":1,\"y\":2,\"width\":9,\"height\":9}");

        // Then
        Assert.Null(WindowStateFile.Parse(json)!.X);
    }
}

public class WindowCaptureTests
{
    [Fact]
    public void Given_a_normal_window_When_captured_Then_its_bounds_and_maximized_flag_are_kept()
    {
        // When
        var state = WindowCapture.From(new WindowRect(10, 20, 1000, 700), maximized: true, minimized: false);

        // Then
        Assert.Equal(new WindowState(10, 20, 1000, 700, true), state);
    }

    [Fact]
    public void Given_a_minimized_window_When_captured_Then_nothing_is_saved_so_it_reopens_as_last_seen_normal()
    {
        // When / Then
        Assert.Null(WindowCapture.From(new WindowRect(-32000, -32000, 160, 28), maximized: false, minimized: true));
    }

    [Theory]
    [InlineData(0, 700)]
    [InlineData(1000, 0)]
    [InlineData(-5, 700)]
    public void Given_a_window_with_no_size_When_captured_Then_nothing_is_saved(int w, int h)
    {
        // When / Then
        Assert.Null(WindowCapture.From(new WindowRect(0, 0, w, h), maximized: false, minimized: false));
    }
}

public class WindowPlacerTests
{
    private static readonly WindowRect Primary = new(0, 0, 1920, 1080);
    private static readonly WindowRect Left = new(-1280, 100, 1280, 720);
    private static readonly WindowRect Above = new(0, -1050, 1920, 1050);

    private static WindowPlacement Place(WindowState? saved, params WindowRect[] areas) => WindowPlacer.Resolve(saved, areas);

    [Fact]
    public void Given_nothing_saved_When_placed_Then_it_is_1400_by_900_centred_on_the_primary_work_area()
    {
        // When
        var p = Place(null, Primary);

        // Then
        Assert.Equal(new WindowPlacement(260, 90, 1400, 900, false), p);
    }

    [Fact]
    public void Given_a_primary_work_area_shorter_than_the_default_When_nothing_saved_Then_the_height_shrinks_to_fit()
    {
        // When
        var p = Place(null, new WindowRect(0, 25, 1440, 875));

        // Then
        Assert.Equal(new WindowPlacement(20, 25, 1400, 875, false), p);
    }

    [Fact]
    public void Given_a_window_fully_on_the_primary_When_placed_Then_it_is_kept_exactly()
    {
        // When
        var p = Place(new WindowState(100, 120, 1000, 700, false), Primary);

        // Then
        Assert.Equal(new WindowPlacement(100, 120, 1000, 700, false), p);
    }

    [Fact]
    public void Given_a_window_on_a_secondary_display_left_of_the_primary_When_it_is_still_attached_Then_negative_coordinates_are_kept()
    {
        // When
        var p = Place(new WindowState(-1200, 150, 1000, 600, false), Primary, Left);

        // Then
        Assert.Equal(new WindowPlacement(-1200, 150, 1000, 600, false), p);
    }

    [Fact]
    public void Given_a_window_on_a_display_above_the_primary_When_it_is_still_attached_Then_negative_y_is_kept()
    {
        // When
        var p = Place(new WindowState(200, -900, 1000, 600, false), Primary, Above);

        // Then
        Assert.Equal(new WindowPlacement(200, -900, 1000, 600, false), p);
    }

    [Fact]
    public void Given_the_secondary_display_was_unplugged_When_placed_Then_it_is_centred_on_the_primary_keeping_its_size_and_maximized_flag()
    {
        // When
        var p = Place(new WindowState(-1200, 150, 1000, 600, true), Primary);

        // Then
        Assert.Equal(new WindowPlacement(460, 240, 1000, 600, true, Fill: Primary), p);
    }

    [Fact]
    public void Given_a_window_hanging_off_the_right_edge_with_enough_showing_When_placed_Then_it_is_pulled_fully_onto_the_display()
    {
        // When
        var p = Place(new WindowState(1800, 100, 1000, 700, false), Primary);

        // Then
        Assert.Equal(new WindowPlacement(920, 100, 1000, 700, false), p);
    }

    [Fact]
    public void Given_exactly_48_pixels_showing_on_both_axes_When_placed_Then_the_position_is_trusted()
    {
        // When
        var p = Place(new WindowState(1920 - 48, 1080 - 48, 1000, 700, false), Primary);

        // Then
        Assert.Equal(new WindowPlacement(920, 380, 1000, 700, false), p);
    }

    [Theory]
    [InlineData(1920 - 47, 100)]
    [InlineData(100, 1080 - 47)]
    [InlineData(-1000 + 47, 100)]
    [InlineData(100, -700 + 47)]
    public void Given_less_than_48_pixels_showing_on_an_axis_When_placed_Then_it_moves_to_the_primary_centre(int x, int y)
    {
        // When
        var p = Place(new WindowState(x, y, 1000, 700, false), Primary);

        // Then
        Assert.Equal(new WindowPlacement(460, 190, 1000, 700, false), p);
    }

    [Fact]
    public void Given_a_window_straddling_two_displays_When_placed_Then_it_snaps_to_the_display_it_overlaps_most()
    {
        // Given: 900 wide, 200 px of it on the primary and 700 on the left display.
        var saved = new WindowState(-700, 150, 900, 500, false);

        // When
        var p = Place(saved, Primary, Left);

        // Then: the left display wins, so the window is pulled fully onto it
        Assert.Equal(new WindowPlacement(-900, 150, 900, 500, false), p);
    }

    [Fact]
    public void Given_a_window_overlapping_two_displays_equally_When_placed_Then_the_earlier_one_wins()
    {
        // Given: 360 px of the window on each of two displays that touch
        var a = new WindowRect(0, 0, 1000, 800);
        var b = new WindowRect(1000, 0, 1000, 800);

        // When
        var p = Place(new WindowState(640, 100, 720, 500, false), a, b);

        // Then
        Assert.Equal(new WindowPlacement(280, 100, 720, 500, false), p);
    }

    [Fact]
    public void Given_a_window_bigger_than_its_display_When_placed_Then_it_shrinks_to_the_work_area()
    {
        // When
        var p = Place(new WindowState(-1200, 150, 1500, 2000, false), Primary, Left);

        // Then
        Assert.Equal(new WindowPlacement(-1280, 100, 1280, 720, false), p);
    }

    [Fact]
    public void Given_a_huge_window_that_matches_no_display_When_placed_Then_it_shrinks_to_the_primary_and_centres()
    {
        // When
        var p = Place(new WindowState(9000, 9000, 5000, 4000, false), Primary);

        // Then
        Assert.Equal(new WindowPlacement(0, 0, 1920, 1080, false), p);
    }

    [Fact]
    public void Given_a_work_area_smaller_than_the_minimum_When_placed_Then_the_window_never_goes_below_the_minimum()
    {
        // When
        var p = Place(new WindowState(0, 0, 1000, 700, false), new WindowRect(0, 0, 600, 400));

        // Then
        Assert.Equal(new WindowPlacement(0, 0, WindowDefaults.MinWidth, WindowDefaults.MinHeight, false), p);
    }

    [Fact]
    public void Given_a_saved_size_below_the_minimum_When_placed_Then_it_is_raised()
    {
        // When
        var p = Place(new WindowState(100, 100, 300, 200, false), Primary);

        // Then
        Assert.Equal(new WindowPlacement(100, 100, WindowDefaults.MinWidth, WindowDefaults.MinHeight, false), p);
    }

    [Fact]
    public void Given_a_saved_size_but_no_position_When_placed_Then_it_is_centred_on_the_primary()
    {
        // When
        var p = Place(new WindowState(null, null, 1000, 700, false), Primary, Left);

        // Then
        Assert.Equal(new WindowPlacement(460, 190, 1000, 700, false), p);
    }

    [Fact]
    public void Given_no_displays_When_placed_Then_the_size_is_kept_and_the_position_is_left_to_the_platform()
    {
        // When
        var p = Place(new WindowState(5, 5, 1000, 700, true));

        // Then
        Assert.Equal(new WindowPlacement(null, null, 1000, 700, true), p);
    }

    [Fact]
    public void Given_a_display_with_a_scale_factor_When_the_work_area_is_in_DIPs_Then_the_same_rule_applies_in_DIPs()
    {
        // Given: a 2x display of 3840x2160 pixels reports 1920x1080 DIPs, and a 1x display to its right starts at x=1920.
        var retina = new WindowRect(0, 0, 1920, 1080);
        var side = new WindowRect(1920, 0, 1280, 1024);

        // When
        var p = Place(new WindowState(2000, 50, 900, 700, false), retina, side);

        // Then
        Assert.Equal(new WindowPlacement(2000, 50, 900, 700, false), p);
    }
}

public class TrailingDebounceTests
{
    private sealed class FakeTimers
    {
        public readonly List<(TimeSpan Delay, Action Fire, bool[] Cancelled)> Pending = [];
        public IDisposable Schedule(TimeSpan delay, Action fire)
        {
            var cancelled = new bool[1];
            Pending.Add((delay, fire, cancelled));
            return new Cancel(cancelled);
        }
        private sealed class Cancel(bool[] flag) : IDisposable { public void Dispose() => flag[0] = true; }
        public void FireLive() { foreach (var t in Pending.Where(p => !p.Cancelled[0]).ToList()) { t.Cancelled[0] = true; t.Fire(); } }
        public void FireEvenIfCancelled() { foreach (var t in Pending.ToList()) t.Fire(); }
    }

    [Fact]
    public void Given_a_burst_of_pokes_When_the_delay_passes_Then_it_runs_once()
    {
        // Given
        var timers = new FakeTimers();
        var runs = 0;
        using var d = new TrailingDebounce(TimeSpan.FromMilliseconds(500), () => runs++, timers.Schedule);

        // When
        d.Poke(); d.Poke(); d.Poke();
        timers.FireLive();

        // Then
        Assert.Equal(1, runs);
        Assert.All(timers.Pending, t => Assert.Equal(TimeSpan.FromMilliseconds(500), t.Delay));
    }

    [Fact]
    public void Given_pokes_in_a_burst_When_the_latest_arrives_Then_every_earlier_timer_is_cancelled()
    {
        // Given
        var timers = new FakeTimers();
        using var d = new TrailingDebounce(TimeSpan.FromMilliseconds(500), () => { }, timers.Schedule);

        // When
        d.Poke(); d.Poke(); d.Poke();

        // Then
        Assert.Equal([true, true, false], timers.Pending.Select(t => t.Cancelled[0]));
    }

    [Fact]
    public void Given_no_poke_When_time_passes_Then_nothing_runs()
    {
        // Given
        var timers = new FakeTimers();
        var runs = 0;
        using var d = new TrailingDebounce(TimeSpan.FromMilliseconds(500), () => runs++, timers.Schedule);

        // When
        timers.FireLive();

        // Then
        Assert.Equal(0, runs);
    }

    [Fact]
    public void Given_a_poke_pending_When_flushed_Then_it_runs_now_and_the_timer_does_not_run_it_again()
    {
        // Given
        var timers = new FakeTimers();
        var runs = 0;
        using var d = new TrailingDebounce(TimeSpan.FromMilliseconds(500), () => runs++, timers.Schedule);
        d.Poke();

        // When
        d.Flush();
        timers.FireEvenIfCancelled();

        // Then
        Assert.Equal(1, runs);
    }

    [Fact]
    public void Given_nothing_pending_When_flushed_Then_it_still_runs_because_a_quit_must_always_save()
    {
        // Given
        var runs = 0;
        using var d = new TrailingDebounce(TimeSpan.FromMilliseconds(500), () => runs++, new FakeTimers().Schedule);

        // When
        d.Flush();

        // Then
        Assert.Equal(1, runs);
    }

    [Fact]
    public void Given_a_superseded_timer_that_still_fires_When_poked_again_Then_only_the_latest_run_counts()
    {
        // Given
        var timers = new FakeTimers();
        var runs = 0;
        using var d = new TrailingDebounce(TimeSpan.FromMilliseconds(500), () => runs++, timers.Schedule);
        d.Poke();
        d.Poke();

        // When: every timer fires, including the cancelled first one
        timers.FireEvenIfCancelled();

        // Then
        Assert.Equal(1, runs);
    }

    [Fact]
    public void Given_a_disposed_debounce_When_a_timer_fires_Then_nothing_runs()
    {
        // Given
        var timers = new FakeTimers();
        var runs = 0;
        var d = new TrailingDebounce(TimeSpan.FromMilliseconds(500), () => runs++, timers.Schedule);
        d.Poke();

        // When
        d.Dispose();
        timers.FireEvenIfCancelled();

        // Then
        Assert.Equal(0, runs);
    }
}

public class WindowStateStoreTests
{
    private static string TempPath() => Path.Combine(Path.GetTempPath(), $"mercury-window-{Guid.NewGuid():N}", "window-state.json");

    [Fact]
    public void Given_a_saved_state_When_a_new_store_loads_Then_it_gets_the_same_state()
    {
        // Given
        var path = TempPath();
        try
        {
            new WindowStateStore(path).Save(new WindowState(10, 20, 1000, 700, true));

            // When
            var loaded = new WindowStateStore(path).Load();

            // Then
            Assert.Equal(new WindowState(10, 20, 1000, 700, true), loaded);
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    [Fact]
    public void Given_no_path_When_loading_and_saving_Then_nothing_is_read_or_written()
    {
        // Given
        var store = new WindowStateStore(null);

        // When
        store.Save(new WindowState(1, 2, 1000, 700, false));

        // Then
        Assert.Null(store.Load());
    }

    [Fact]
    public void Given_a_missing_or_unreadable_file_When_loading_Then_there_is_no_state_and_no_throw()
    {
        // Given
        var path = TempPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            // When / Then
            Assert.Null(new WindowStateStore(path).Load());
            File.WriteAllText(path, "{{{");
            Assert.Null(new WindowStateStore(path).Load());
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    [Fact]
    public void Given_a_file_with_an_unknown_field_When_the_state_is_saved_Then_the_field_survives_on_disk()
    {
        // Given
        var path = TempPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{\"width\":900,\"height\":600,\"later\":true}");
        try
        {
            // When
            new WindowStateStore(path).Save(new WindowState(1, 2, 1000, 700, false));

            // Then
            Assert.Contains("\"later\"", File.ReadAllText(path));
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    [Fact]
    public void Given_the_same_state_twice_When_saved_Then_the_file_is_written_once()
    {
        // Given
        var path = TempPath();
        try
        {
            var store = new WindowStateStore(path);
            var state = new WindowState(1, 2, 1000, 700, false);
            store.Save(state);
            var first = File.GetLastWriteTimeUtc(path);
            File.SetLastWriteTimeUtc(path, first.AddMinutes(-5));

            // When
            store.Save(state);

            // Then
            Assert.Equal(first.AddMinutes(-5), File.GetLastWriteTimeUtc(path));
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    [Fact]
    public void Given_a_folder_that_cannot_be_written_When_saved_Then_it_logs_and_does_not_throw()
    {
        // Given: the "folder" is a file
        var blocker = Path.Combine(Path.GetTempPath(), $"mercury-window-{Guid.NewGuid():N}");
        File.WriteAllText(blocker, "x");
        var logged = new List<string>();
        try
        {
            // When
            new WindowStateStore(Path.Combine(blocker, "window-state.json"), logged.Add).Save(new WindowState(1, 2, 1000, 700, false));

            // Then
            Assert.Single(logged);
        }
        finally { File.Delete(blocker); }
    }
}
