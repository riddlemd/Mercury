using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Mercury.Core.Groups.Store;

/// <summary>
/// Where the group store lives on a machine, under its root Hermes home:
/// <c>mercury/groups/&lt;id&gt;/group.md</c>, <c>meta.json</c>, <c>activity.jsonl</c>, <c>lease.json</c> (reserved) and
/// <c>mercury/settings.json</c>. A home written with backslashes (or a drive letter) is a Windows machine and gets
/// backslashes; anything else gets forward slashes.
/// </summary>
public static partial class StorePaths
{
    public const string GroupFileName = "group.md";
    public const string MetaFileName = "meta.json";
    public const string ActivityFileName = "activity.jsonl";

    /// <summary>Reserved for a later write lease; nothing reads or writes it yet.</summary>
    public const string LeaseFileName = "lease.json";

    public static char Separator(string home) =>
        home.Contains('\\') || (home.Length >= 2 && home[1] == ':' && char.IsAsciiLetter(home[0])) ? '\\' : '/';

    public static string Join(string home, params string[] parts)
    {
        var sep = Separator(home);
        var sb = new StringBuilder(home.TrimEnd('/', '\\'));
        foreach (var part in parts) sb.Append(sep).Append(part.Trim('/', '\\'));
        return sb.ToString();
    }

    public static string Root(string home) => Join(home, "mercury");

    public static string Groups(string home) => Join(home, "mercury", "groups");

    public static string GroupDir(string home, string id) => Join(home, "mercury", "groups", id);

    public static string GroupFile(string home, string id) => Join(home, "mercury", "groups", id, GroupFileName);

    public static string Meta(string home, string id) => Join(home, "mercury", "groups", id, MetaFileName);

    public static string Activity(string home, string id) => Join(home, "mercury", "groups", id, ActivityFileName);

    public static string Lease(string home, string id) => Join(home, "mercury", "groups", id, LeaseFileName);

    public static string Settings(string home) => Join(home, "mercury", "settings.json");

    /// <summary>A store id: lower-case letters, digits and dashes, starting with a letter or digit (a folder name on every OS).</summary>
    public static bool ValidId(string? id) => id is not null && IdShape().IsMatch(id);

    /// <summary>A new group's id: the name's slug (cut to 40), a dash and 6 random hex digits, so two Mercury instances
    /// making a group of the same name never collide.</summary>
    public static string NewId(string name, Func<string>? random = null)
    {
        var slug = GroupMembership.Slug(name);
        if (slug.Length > 40) slug = slug[..40].TrimEnd('-', '_');
        slug = slug.Replace('_', '-');
        var tail = (random ?? (() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3))))();
        return slug.Length == 0 ? $"group-{tail}" : $"{slug}-{tail}";
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$")]
    private static partial Regex IdShape();
}
