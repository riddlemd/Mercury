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
