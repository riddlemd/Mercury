using Mercury.Core.Settings;

namespace Mercury.App;

/// <summary>The one way a settings control saves: <see cref="SettingsPageState.RunAsync"/>, then the brief "Saved"
/// goes quiet on its own.</summary>
public static class SettingsSaves
{
    public static async Task<bool> SaveAsync(this SettingsPageState page, string key, Func<Task> write, Action? revert = null)
    {
        var ok = await page.RunAsync(key, write, revert);
        if (!ok || page.StatusOf(key) is not { State: RowState.Saved } saved) return ok;
        _ = ExpireLater(page, key, saved.Ticket);
        return true;
    }

    private static async Task ExpireLater(SettingsPageState page, string key, int ticket)
    {
        await Task.Delay(SettingsPageState.SavedFor);
        page.Expire(key, ticket);
    }
}
