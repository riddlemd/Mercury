namespace Mercury.Core.Settings;

/// <summary>Typed secrets are cleared when a save starts; a refused save puts them back unless the person has typed again.</summary>
public static class SecretDrafts
{
    /// <summary>The text to show after a refused save: what the person typed since wins, else what they had typed before.</summary>
    public static string Restore(string current, string typed) => current.Length == 0 ? typed : current;

    /// <summary>Puts <paramref name="typed"/> values back into <paramref name="current"/> for every field that is still empty.</summary>
    public static void Restore(IDictionary<string, string> current, IReadOnlyDictionary<string, string> typed)
    {
        foreach (var (field, value) in typed)
            if (!(current.TryGetValue(field, out var now) && now.Length > 0)) current[field] = value;
    }
}
