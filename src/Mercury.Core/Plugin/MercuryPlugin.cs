using System.Globalization;
using System.Text.RegularExpressions;
using Mercury.Core.Groups.Store;

namespace Mercury.Core.Plugin;

/// <summary>One file of the plugin as installed: its name in the plugin folder and its text.</summary>
public sealed record PluginFile(string Name, string Text);

/// <summary>
/// The Mercury Hermes plugin this build ships (the repo's <c>plugins/mercury</c>, embedded at build time): its runtime files and
/// its version, read from its own <c>plugin.yaml</c>. Hermes keeps user plugins per profile home, so Mercury installs a copy into
/// each profile's <c>plugins/mercury</c>. Design: <c>docs/mercury-plugin.md</c>.
/// </summary>
public static class MercuryPluginPackage
{
    /// <summary>The plugin's key in Hermes (folder name, <c>plugins.enabled</c> entry).</summary>
    public const string Key = "mercury";

    private static readonly string[] Names = ["plugin.yaml", "__init__.py", "rules.py", "board.py", "agent_message.py", "reply_keeper.py", "collab.py", "request_watcher.py", "identity.py", "rules_notice.py", "claims.py", "serve_keeper.py", "serve_refresh.py"];

    private static readonly Lazy<IReadOnlyList<PluginFile>> Loaded = new(() =>
    [
        .. Names.Select(name =>
        {
            using var stream = typeof(MercuryPluginPackage).Assembly.GetManifestResourceStream("Mercury.Core.Plugin." + name)
                ?? throw new InvalidOperationException($"the plugin's {name} isn't embedded in this build");
            using var reader = new StreamReader(stream);
            return new PluginFile(name, reader.ReadToEnd().Replace("\r\n", "\n"));
        }),
    ]);

    public static IReadOnlyList<PluginFile> Files => Loaded.Value;

    public static string Version => PluginManifest.Version(Files[0].Text) ?? throw new InvalidOperationException("the plugin's manifest has no version");
}

/// <summary>Reads a plugin manifest's version and compares versions.</summary>
public static partial class PluginManifest
{
    /// <summary>The <c>version:</c> value of a <c>plugin.yaml</c> (quotes and a trailing comment dropped), or null.</summary>
    public static string? Version(string? yaml)
    {
        foreach (var line in (yaml ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            var match = VersionLine().Match(line);
            if (!match.Success) continue;
            var value = match.Groups[1].Value.Trim();
            if (value.Length >= 2 && value[0] == value[^1] && value[0] is '"' or '\'') value = value[1..^1].Trim();
            return value.Length > 0 ? value : null;
        }
        return null;
    }

    /// <summary>Compares dotted versions number by number (a missing part is 0; a part that isn't a number counts as -1).</summary>
    public static int Compare(string a, string b)
    {
        var (x, y) = (Parts(a), Parts(b));
        for (var i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            var (p, q) = (i < x.Length ? x[i] : 0, i < y.Length ? y[i] : 0);
            if (p != q) return p.CompareTo(q);
        }
        return 0;
    }

    private static int[] Parts(string version) =>
        [.. version.Trim().Split('.').Select(p => int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : -1)];

    [GeneratedRegex(@"^version:\s*([^#]*?)\s*(?:#.*)?$")]
    private static partial Regex VersionLine();
}

/// <summary>Where the plugin lives in a profile home: <c>&lt;home&gt;/plugins/mercury</c> (Hermes's user plugin folder).</summary>
public static class PluginPaths
{
    public static string Dir(string profileHome) => StorePaths.Join(profileHome, "plugins", MercuryPluginPackage.Key);

    public static string File(string profileHome, string name) => StorePaths.Join(profileHome, "plugins", MercuryPluginPackage.Key, name);
}
