using Mercury.Core.Shell;

namespace Mercury.Tests;

public class ShellLayoutDeviceTests
{
    [Fact]
    public void Given_an_open_device_group_When_toggled_twice_Then_it_minimizes_and_opens_again()
    {
        // Given
        var layout = new ShellLayout();

        // When
        var minimized = layout.ToggleDevice(ShellLayout.LocalDevice);
        var reopened = minimized.ToggleDevice(ShellLayout.LocalDevice);

        // Then
        Assert.False(layout.IsDeviceCollapsed(ShellLayout.LocalDevice));
        Assert.True(minimized.IsDeviceCollapsed(ShellLayout.LocalDevice));
        Assert.False(reopened.IsDeviceCollapsed(ShellLayout.LocalDevice));
    }

    [Fact]
    public void Given_a_model_vendor_folded_in_the_picker_When_the_app_restarts_Then_it_is_still_folded_and_unfolds_on_a_second_toggle()
    {
        // Given
        var path = Path.Combine(Path.GetTempPath(), $"mercury-layout-{Guid.NewGuid():N}.json");
        try
        {
            new ShellLayoutStore(path).Update(l => l.ToggleModelVendor("anthropic"));

            // When
            var reloaded = new ShellLayoutStore(path);
            var unfolded = reloaded.Layout.ToggleModelVendor("anthropic");

            // Then
            Assert.Equal(["anthropic"], reloaded.Layout.CollapsedModelVendors);
            Assert.False(reloaded.Layout.IsDeviceCollapsed("anthropic"));
            Assert.Empty(unfolded.CollapsedModelVendors);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Given_a_folded_schedule_section_When_the_layout_is_reloaded_Then_it_stays_folded_until_toggled_again()
    {
        // Given
        var path = Path.Combine(Path.GetTempPath(), $"mercury-layout-{Guid.NewGuid():N}.json");
        try
        {
            new ShellLayoutStore(path).Update(l => l.ToggleScheduleSection("m:tower").ToggleScheduleSection("a:tower/coder"));

            // When
            var reloaded = new ShellLayoutStore(path);
            var unfolded = reloaded.Layout.ToggleScheduleSection("m:tower");

            // Then
            Assert.Equal(["a:tower/coder", "m:tower"], reloaded.Layout.CollapsedScheduleSections.Order());
            Assert.Empty(reloaded.Layout.CollapsedModelVendors);
            Assert.Equal(["a:tower/coder"], unfolded.CollapsedScheduleSections);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Given_two_device_groups_When_one_is_minimized_Then_the_other_stays_open()
    {
        // Given / When
        var layout = new ShellLayout().ToggleDevice("remote-1");

        // Then
        Assert.True(layout.IsDeviceCollapsed("remote-1"));
        Assert.False(layout.IsDeviceCollapsed(ShellLayout.LocalDevice));
    }

    [Fact]
    public void Given_a_minimized_group_When_the_app_restarts_Then_it_is_still_minimized()
    {
        // Given
        var path = Path.Combine(Path.GetTempPath(), $"mercury-layout-{Guid.NewGuid():N}.json");
        try
        {
            new ShellLayoutStore(path).Update(l => l.ToggleDevice(ShellLayout.LocalDevice));

            // When
            var reloaded = new ShellLayoutStore(path);

            // Then
            Assert.True(reloaded.Layout.IsDeviceCollapsed(ShellLayout.LocalDevice));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
