using System.Text.Json;
using Mercury.Core.Attention;
using Mercury.Core.Settings;
using Mercury.Core.Shell;

namespace Mercury.Tests;

public class AttentionSettingsTests
{
    [Fact]
    public void Given_a_new_layout_When_read_Then_every_notification_switch_and_sound_are_on()
    {
        // When
        var settings = new ShellLayout().Notifications;

        // Then
        Assert.Equal((true, true, true, true, true, true), (settings.Enabled, settings.Approval, settings.Question, settings.Finished, settings.Failed, settings.Sound));
    }

    [Fact]
    public void Given_a_saved_layout_from_before_notifications_When_loaded_Then_notifications_are_on()
    {
        // Given
        var dir = Directory.CreateTempSubdirectory("mercury-attention-");
        var path = Path.Combine(dir.FullName, "layout.json");
        File.WriteAllText(path, """{"ChatsWidth":300}""");

        // When
        var layout = new ShellLayoutStore(path).Layout;

        // Then
        Assert.Equal(300, layout.ChatsWidth);
        Assert.Equal(new AttentionSettings(), layout.Notifications);
        dir.Delete(recursive: true);
    }

    [Fact]
    public void Given_switches_turned_off_When_saved_and_loaded_again_Then_they_stay_off()
    {
        // Given
        var dir = Directory.CreateTempSubdirectory("mercury-attention-");
        var path = Path.Combine(dir.FullName, "layout.json");
        var store = new ShellLayoutStore(path);

        // When
        store.Update(l => l with { Notifications = l.Notifications with { Finished = false, Sound = false } });
        var loaded = new ShellLayoutStore(path).Layout.Notifications;

        // Then
        Assert.Equal((true, false, false), (loaded.Enabled, loaded.Finished, loaded.Sound));
        dir.Delete(recursive: true);
    }

    [Fact]
    public void Given_the_settings_catalog_When_read_Then_a_notifications_area_lists_the_master_switch_each_kind_and_sound()
    {
        // When
        var area = SettingsCatalog.Find("notifications");

        // Then
        Assert.NotNull(area);
        Assert.Equal(SettingsScope.App, area.Scope);
        Assert.Equal(
            ["notify-allow", "notify-approval", "notify-question", "notify-finished", "notify-failed", "notify-sound"],
            area.Panels.SelectMany(p => p.Rows).Select(r => r.Key));
        Assert.Equal("Allow notifications", SettingsCatalog.Label("notify-allow"));
        Assert.Equal("Play sound", SettingsCatalog.Label("notify-sound"));
    }

    [Fact]
    public void Given_settings_When_serialized_Then_the_keys_are_stable_names()
    {
        // When
        var json = JsonSerializer.Serialize(new AttentionSettings());

        // Then
        Assert.Equal("""{"Enabled":true,"Approval":true,"Question":true,"Finished":true,"Failed":true,"Sound":true}""", json);
    }
}
