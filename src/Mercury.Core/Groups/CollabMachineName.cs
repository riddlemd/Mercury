using System.Text.Json;
using System.Text.Json.Nodes;
using Mercury.Core.Settings;

namespace Mercury.Core.Groups;

/// <summary>What a machine calls itself against what its group's members call it: <see cref="Name"/> is the name the plugin
/// compares (the setting, else the hostname; <see cref="Source"/> says which), <see cref="Members"/> the machine names the
/// group files give the members hosted there.</summary>
public sealed record NameMismatch(string Name, string Source, IReadOnlyList<string> Members);

/// <summary>
/// The name a machine goes by in collab groups. The plugin (<c>plugins/mercury/identity.py</c>) matches the computer's hostname with
/// a member's <c>machine</c>, case and domain ignored; the Hermes setting <c>mercury.machine_name</c> in the machine's root config
/// replaces the hostname when it is not blank. Keep the matching rule in step with that file.
/// </summary>
public static class CollabMachineName
{
    public const string SettingSource = "setting";
    public const string HostnameSource = "hostname";

    /// <summary>The setting in a root config record (<c>GET /api/config</c>); null when blank or absent.</summary>
    public static string? Configured(JsonNode? config) =>
        config?["mercury"] is JsonObject block && block["machine_name"] is JsonValue v && v.GetValueKind() == JsonValueKind.String
        && v.GetValue<string>().Trim() is { Length: > 0 } name ? name : null;

    /// <summary>The sparse config write for a name; a blank name writes an empty string, which the plugin reads as unset.</summary>
    public static JsonObject Patch(string? name) => ConfigPatch.Of(("mercury.machine_name", name?.Trim() ?? ""));

    public static string Effective(string? configured, string? hostname) => configured ?? hostname ?? "";

    /// <summary>Are two machine names one machine? Case and any domain do not count; a blank name is no machine.</summary>
    public static bool Same(string? a, string? b) => Short(a) is { Length: > 0 } s && s == Short(b);

    private static string Short(string? name)
    {
        var t = (name ?? "").Trim();
        var dot = t.IndexOf('.');
        return (dot > 0 ? t[..dot] : t).ToLowerInvariant();
    }

    /// <summary>The mismatch for a machine that hosts members whose group files name it <paramref name="memberMachines"/>; null when
    /// there is none, when the machine hosts no member, or when it can't say what it calls itself.</summary>
    public static NameMismatch? Check(IReadOnlyCollection<string> memberMachines, string? configured, string? hostname)
    {
        var name = Effective(configured, hostname);
        if (memberMachines.Count == 0 || name.Length == 0 || memberMachines.Any(m => Same(m, name))) return null;
        return new NameMismatch(name, configured is null ? HostnameSource : SettingSource, [.. memberMachines.Distinct(StringComparer.OrdinalIgnoreCase)]);
    }
}
