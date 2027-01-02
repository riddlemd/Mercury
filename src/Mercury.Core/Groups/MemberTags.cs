using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Mercury.Core.Gateway;

namespace Mercury.Core.Groups;

/// <summary>What a tag says about a member's machine, in display order.</summary>
public enum TagCategory { Os, Architecture, Hardware, Environment, Custom }

/// <summary>One tag of the known vocabulary.</summary>
public sealed record TagInfo(string Tag, TagCategory Category, string Hint);

/// <summary>What a machine reports about itself: Hermes <c>GET /api/system/stats</c> <c>os</c> (<c>platform.system()</c>),
/// <c>arch</c> (<c>platform.machine()</c>) and <c>platform</c> (<c>platform.platform()</c>). It reports no GPU.</summary>
public sealed record HostSystem(string? Os, string? Arch, string? Platform, string? Hostname = null)
{
    public static HostSystem FromStats(JsonNode? stats)
    {
        static string? Text(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim() is { Length: > 0 } t ? t : null;
        return stats is JsonObject o ? new HostSystem(Text(o, "os"), Text(o, "arch"), Text(o, "platform"), Text(o, "hostname")) : new HostSystem(null, null, null);
    }

    /// <summary>This machine, from the runtime (no gateway needed).</summary>
    public static HostSystem Local()
    {
        var os = OperatingSystem.IsMacOS() ? "Darwin" : OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsAndroid() ? "Android"
            : OperatingSystem.IsIOS() ? "iOS" : OperatingSystem.IsLinux() ? "Linux" : null;
        return new HostSystem(os, ArchitectureName(RuntimeInformation.OSArchitecture), RuntimeInformation.OSDescription);
    }

    public static string? ArchitectureName(Architecture architecture) => architecture switch
    {
        Architecture.X64 => "x64", Architecture.Arm64 => "arm64", Architecture.X86 => "x86", Architecture.Arm => "arm", _ => null,
    };
}

/// <summary>
/// A member's tags: what it covers (operating system, architecture, hardware, environment, anything else). Tags are
/// lower-case tokens; free text (something typed or hand-written) is turned into them here. Rules:
/// <c>docs/collab-groups.md</c> § Member tags.
/// </summary>
public static partial class MemberTags
{
    public const int MaxCustomLength = 32;

    /// <summary>The known tags, by category, in display order.</summary>
    public static IReadOnlyList<TagInfo> Vocabulary { get; } =
    [
        new("windows", TagCategory.Os, "Windows"), new("macos", TagCategory.Os, "macOS"), new("linux", TagCategory.Os, "Linux"),
        new("android", TagCategory.Os, "Android"), new("ios", TagCategory.Os, "iOS and iPadOS"),
        new("x64", TagCategory.Architecture, "64-bit Intel or AMD (amd64, x86_64)"), new("x86", TagCategory.Architecture, "32-bit Intel or AMD (i386, i686)"),
        new("arm64", TagCategory.Architecture, "64-bit ARM (aarch64, Apple silicon)"), new("arm", TagCategory.Architecture, "32-bit ARM (armv7)"),
        new("gpu", TagCategory.Hardware, "Has a GPU"), new("cuda", TagCategory.Hardware, "NVIDIA CUDA"), new("metal", TagCategory.Hardware, "Apple Metal"),
        new("rocm", TagCategory.Hardware, "AMD ROCm"), new("npu", TagCategory.Hardware, "Neural processing unit"),
        new("docker", TagCategory.Environment, "Runs in a container"), new("wsl", TagCategory.Environment, "Windows Subsystem for Linux"),
        new("vm", TagCategory.Environment, "Runs in a virtual machine"),
    ];

    private static readonly Dictionary<string, TagInfo> ByTag = Vocabulary.ToDictionary(t => t.Tag);

    private static readonly Dictionary<string, int> Rank = Vocabulary.Select((t, i) => (t.Tag, i)).ToDictionary(p => p.Tag, p => p.i);

    // Spellings that mean a known tag. A row's tags are what the spelling stands for; the last one is the tag it is offered under in completions.
    private static readonly Dictionary<string, string[]> Aliases = Build(
        ("windows", "win win32 win64 winnt"),
        ("macos", "mac osx darwin macintosh"),
        ("linux", "ubuntu debian fedora centos rhel"),
        ("ios", "iphone ipad ipados"),
        ("x64", "amd64 intel64"),
        ("x86", "i386 i486 i586 i686 ia32"),
        ("arm64", "aarch64 arm64e armv8 armv9"),
        ("arm", "arm32 armv6 armv7 armv7l armhf"),
        ("gpu", "gpus"),
        ("gpu cuda", "nvidia cuda"),
        ("gpu metal", "metal"),
        ("gpu rocm", "rocm"),
        ("docker", "container containers"),
        ("wsl", "wsl1 wsl2"),
        ("vm", "virtualmachine"));

    private static Dictionary<string, string[]> Build(params (string Tags, string Names)[] rows)
    {
        var map = new Dictionary<string, string[]>();
        foreach (var info in Vocabulary) map[info.Tag] = [info.Tag];
        foreach (var (tags, names) in rows)
            foreach (var name in names.Split(' ')) map[name] = tags.Split(' ');
        return map;
    }

    private static readonly HashSet<string> Stop = ["and", "with", "on", "in", "for", "the", "bit", "bits"];

    public static TagCategory CategoryOf(string tag) => ByTag.TryGetValue(tag, out var info) ? info.Category : TagCategory.Custom;

    public static string CategoryName(TagCategory category) => category switch
    {
        TagCategory.Os => "Operating system", TagCategory.Architecture => "Architecture", TagCategory.Hardware => "Hardware",
        TagCategory.Environment => "Environment", _ => "Custom",
    };

    /// <summary>Free text as tags: split at commas, each piece read word by word (<c>linux-arm64 (Docker)</c> is <c>linux</c>,
    /// <c>arm64</c>, <c>docker</c>); a piece with no known word is one slugged custom tag. Display order, no repeats.</summary>
    public static IReadOnlyList<string> Normalize(string? text)
    {
        var tags = new List<string>();
        foreach (var piece in (text ?? "").Split(','))
            tags.AddRange(Piece(piece));
        return Order(tags);
    }

    /// <summary>Each item read as <see cref="Normalize(string?)"/>, merged.</summary>
    public static IReadOnlyList<string> NormalizeAll(IEnumerable<string> items) => Order(items.SelectMany(i => Normalize(i)));

    /// <summary>The tags without repeats: operating system, architecture, hardware, environment (each in vocabulary order), then custom tags as first seen.</summary>
    public static IReadOnlyList<string> Order(IEnumerable<string> tags) =>
        [.. tags.Distinct().Select((t, i) => (t, i)).OrderBy(p => ByTag.TryGetValue(p.t, out var info) ? (int)info.Category : (int)TagCategory.Custom)
            .ThenBy(p => Rank.GetValueOrDefault(p.t, int.MaxValue)).ThenBy(p => p.i).Select(p => p.t)];

    private static List<string> Piece(string piece)
    {
        var text = PhraseSixtyFour().Replace(piece.ToLowerInvariant(), " x64 ");
        text = AppleSilicon().Replace(text, " arm64 ");
        text = MacOsX().Replace(text, " macos ");
        text = VirtualMachine().Replace(text, " vm ");
        var known = new List<string>();
        var unknown = new List<string>();
        var afterOs = false;
        foreach (Match m in Word().Matches(text))
        {
            var word = m.Value.Trim('.', '+');
            if (word.Length == 0 || Stop.Contains(word)) continue;
            if (afterOs && Version().IsMatch(word)) continue;
            if (Resolve(word) is { } tags)
            {
                known.AddRange(tags);
                afterOs = tags.Any(t => CategoryOf(t) == TagCategory.Os);
            }
            else
            {
                unknown.Add(word);
                afterOs = false;
            }
        }
        var result = known;
        if (known.Count == 0 && unknown.Count > 0) result.Add(Slug(string.Join('-', unknown)));
        else result.AddRange(unknown.Select(Slug));
        result.RemoveAll(t => t.Length == 0);
        return result;
    }

    private static string[]? Resolve(string word) =>
        Aliases.TryGetValue(word, out var tags) ? tags : WindowsNumbered().IsMatch(word) ? ["windows"] : null;

    private static string Slug(string text)
    {
        var slug = text.Trim('-', '.', '+');
        if (slug.Length > MaxCustomLength) slug = slug[..MaxCustomLength].Trim('-', '.', '+');
        return slug;
    }

    /// <summary>Vocabulary tags (not in <paramref name="have"/>) whose name or alias starts with what is typed, in display order;
    /// all of them when nothing is typed.</summary>
    public static IReadOnlyList<TagInfo> Complete(string? typed, IEnumerable<string> have)
    {
        var start = (typed ?? "").Trim().ToLowerInvariant();
        var chosen = have.ToHashSet();
        return [.. Vocabulary.Where(t => !chosen.Contains(t.Tag)
            && (t.Tag.StartsWith(start, StringComparison.Ordinal)
                || Aliases.Any(a => a.Value[^1] == t.Tag && a.Key.StartsWith(start, StringComparison.Ordinal))))];
    }

    /// <summary>Tags a machine's reported system supports: its operating system and architecture, <c>wsl</c> when its platform says
    /// Linux under Microsoft's kernel, and <c>gpu</c> + <c>metal</c> for macOS (Metal ships with it). Hermes reports no GPU, so no
    /// other hardware or environment is suggested.</summary>
    public static IReadOnlyList<string> Suggest(HostSystem? host)
    {
        if (host is null) return [];
        var tags = new List<string>();
        foreach (var field in new[] { host.Os, host.Arch })
            tags.AddRange(Normalize(field).Where(t => CategoryOf(t) != TagCategory.Custom));
        if (tags.Contains("linux") && host.Platform is { } platform
            && (platform.Contains("microsoft", StringComparison.OrdinalIgnoreCase) || platform.Contains("wsl", StringComparison.OrdinalIgnoreCase)))
            tags.Add("wsl");
        if (tags.Contains("macos")) tags.AddRange(["gpu", "metal"]);
        return Order(tags);
    }

    /// <summary><see cref="Suggest(HostSystem?)"/> with what the machine measured itself (<c>machine.facts</c>), when its Hermes has it:
    /// its native architecture wins over the reported one (an x64 Python on an ARM machine reports x64); <c>gpu</c> for an NVIDIA, AMD or
    /// Apple GPU, with <c>cuda</c> for NVIDIA and <c>metal</c> for Apple (an Intel GPU is usually built in, so it isn't offered);
    /// <c>wsl</c> and <c>docker</c> for a WSL or container machine. Only offered: nothing is written without the person picking it.</summary>
    public static IReadOnlyList<string> Suggest(HostSystem? host, MachineFacts? facts)
    {
        if (facts is null) return Suggest(host);
        var measured = new List<string>();
        foreach (var field in new[] { facts.OsFamily, facts.NativeArch })
            measured.AddRange(Normalize(field).Where(t => CategoryOf(t) != TagCategory.Custom));
        var tags = Suggest(host).ToList();
        // One machine has one OS and one architecture: the measured one replaces what the stats route guessed.
        foreach (var category in new[] { TagCategory.Os, TagCategory.Architecture })
            if (measured.Any(t => CategoryOf(t) == category)) tags.RemoveAll(t => CategoryOf(t) == category);
        tags.AddRange(measured);
        switch (facts.GpuClass)
        {
            case "nvidia": tags.AddRange(["gpu", "cuda"]); break;
            case "amd": tags.Add("gpu"); break;
            case "apple_silicon": tags.AddRange(["gpu", "metal"]); break;
        }
        if (facts.HasNvidiaGpu) tags.AddRange(["gpu", "cuda"]);
        if (tags.Contains("macos")) tags.AddRange(["gpu", "metal"]);
        if (facts.Wsl) tags.Add("wsl");
        if (facts.Container) tags.Add("docker");
        return Order(tags);
    }

    [GeneratedRegex(@"x86[_\- ]64")]
    private static partial Regex PhraseSixtyFour();

    [GeneratedRegex(@"apple[\s_\-]*silicon")]
    private static partial Regex AppleSilicon();

    [GeneratedRegex(@"mac\s*os(\s*x)?")]
    private static partial Regex MacOsX();

    [GeneratedRegex(@"virtual\s*machine")]
    private static partial Regex VirtualMachine();

    [GeneratedRegex(@"[\p{L}\p{N}.+]+")]
    private static partial Regex Word();

    [GeneratedRegex(@"^\d+(\.\d+)*$")]
    private static partial Regex Version();

    [GeneratedRegex(@"^(win|windows)(\d+|server\d*)$")]
    private static partial Regex WindowsNumbered();
}

/// <summary>What the tag box of the member dialog and the member settings does with typing, Enter, commas, clicks and
/// Backspace. The page only draws it.</summary>
public sealed class TagEditorState(IEnumerable<string> tags)
{
    private List<string> _tags = [.. MemberTags.NormalizeAll(tags)];

    public IReadOnlyList<string> Tags => _tags;

    /// <summary>What is typed in the box and not yet added.</summary>
    public string Text { get; private set; } = "";

    /// <summary>The menu under the box: vocabulary tags matching the typed text that are not chosen yet.</summary>
    public IReadOnlyList<TagInfo> Completions => MemberTags.Complete(Text, _tags);

    /// <summary>The box's text changed. Everything before a comma is added at once. True when the tags changed.</summary>
    public bool Typed(string text)
    {
        var comma = text.LastIndexOf(',');
        if (comma < 0)
        {
            Text = text;
            return false;
        }
        var changed = AddText(text[..comma]);
        Text = text[(comma + 1)..].TrimStart();
        return changed;
    }

    /// <summary>Enter: the typed text is added and the box empties. True when the tags changed.</summary>
    public bool Commit()
    {
        var typed = Text;
        Text = "";
        return AddText(typed);
    }

    /// <summary>Any text added as tags. True when the tags changed.</summary>
    public bool Add(string text) => AddText(text);

    /// <summary>A clicked completion or suggestion: added, and whatever was typed is cleared (it was a search for this tag).
    /// True when the tags changed.</summary>
    public bool Pick(string tag)
    {
        Text = "";
        return AddText(tag);
    }

    public bool Remove(string tag)
    {
        var wanted = tag.Trim().ToLowerInvariant();
        return _tags.Remove(wanted);
    }

    /// <summary>Backspace in an empty box removes the last tag. True when it did.</summary>
    public bool Backspace()
    {
        if (Text.Length > 0 || _tags.Count == 0) return false;
        _tags.RemoveAt(_tags.Count - 1);
        return true;
    }

    /// <summary>The offered tags the person hasn't chosen.</summary>
    public IReadOnlyList<string> Remaining(IEnumerable<string> offered) => [.. offered.Where(t => !_tags.Contains(t))];

    private bool AddText(string text)
    {
        var merged = MemberTags.NormalizeAll([.. _tags, .. MemberTags.Normalize(text)]);
        if (merged.SequenceEqual(_tags)) return false;
        _tags = [.. merged];
        return true;
    }
}
