using System.Text.Json;

namespace Mercury.Core.Shell;

public enum ShellSection { Chats, Agents, Skills, Schedules, Settings }

/// <summary>The window's layout choices that survive a restart.</summary>
public sealed record ShellLayout
{
    public const int MinChatsWidth = 220;
    public const int MaxChatsWidth = 560;
    public const int DefaultChatsWidth = 288;

    public int ChatsWidth { get; init; } = DefaultChatsWidth;
    public bool ChatsCollapsed { get; init; }
    public ShellSection Section { get; init; } = ShellSection.Chats;

    /// <summary>Profiles the user expanded (true) or collapsed (false) in the panel; absent ones follow <see cref="AutoExpand"/>.</summary>
    public System.Collections.Immutable.ImmutableDictionary<string, bool> ProfileExpansion { get; init; } =
        System.Collections.Immutable.ImmutableDictionary<string, bool>.Empty;

    /// <summary>Whether a profile's card is open: the user's choice, else open when it has a session from the last week.</summary>
    public bool IsExpanded(string profile, DateTimeOffset? newestActivity, DateTimeOffset now) =>
        ProfileExpansion.TryGetValue(profile, out var chosen) ? chosen : AutoExpand(newestActivity, now);

    public static bool AutoExpand(DateTimeOffset? newestActivity, DateTimeOffset now) =>
        newestActivity is { } t && now - t < TimeSpan.FromDays(7);

    /// <summary>The key of this device's group in the chats panel; each remote gateway gets a key of its own.</summary>
    public const string LocalDevice = "local";

    /// <summary>Machine groups the user minimized in the chats panel.</summary>
    public System.Collections.Immutable.ImmutableHashSet<string> CollapsedDevices { get; init; } =
        System.Collections.Immutable.ImmutableHashSet<string>.Empty;

    public bool IsDeviceCollapsed(string device) => CollapsedDevices.Contains(device);

    public ShellLayout ToggleDevice(string device) => this with
    {
        CollapsedDevices = CollapsedDevices.Contains(device) ? CollapsedDevices.Remove(device) : CollapsedDevices.Add(device),
    };

    public ShellLayout WithChatsWidth(int width) => this with { ChatsWidth = Math.Clamp(width, MinChatsWidth, MaxChatsWidth) };

    /// <summary>Hand-picked orders from dragging in the chats panel, one per list: <see cref="DevicesList"/>, a machine's
    /// agents (<see cref="ProfilesList"/>), an agent's chats (<see cref="ChatsList"/>). A list never shown in an order
    /// keeps its natural one.</summary>
    public System.Collections.Immutable.ImmutableDictionary<string, System.Collections.Immutable.ImmutableList<string>> Orders { get; init; } =
        System.Collections.Immutable.ImmutableDictionary<string, System.Collections.Immutable.ImmutableList<string>>.Empty;

    public const string DevicesList = "devices";

    public static string ProfilesList(string device) => $"profiles:{device}";

    public static string ChatsList(string device, string profile) => $"chats:{device}/{profile}";

    public IReadOnlyList<string> OrderOf(string list) => Orders.TryGetValue(list, out var order) ? order : [];

    public ShellLayout WithOrder(string list, IEnumerable<string> ids) => this with
    {
        Orders = Orders.SetItem(list, [.. ids.Distinct(StringComparer.Ordinal)]),
    };

    /// <summary>The footer's shown items, left to right; null until the person changes them (then <see cref="FooterItems.Default"/>).</summary>
    public System.Collections.Immutable.ImmutableList<string>? Footer { get; init; }

    public const string FooterList = "footer";

    public IReadOnlyList<string> FooterShown =>
        Footer is null ? FooterItems.Default : [.. Footer.Where(FooterItems.Known).Distinct(StringComparer.Ordinal)];

    /// <summary>Shows a hidden item (at the right end) or hides a shown one.</summary>
    public ShellLayout ToggleFooterItem(string id)
    {
        var shown = FooterShown;
        return this with { Footer = shown.Contains(id) ? [.. shown.Where(i => i != id)] : [.. shown, id] };
    }

    /// <summary>A drag reordered the footer. <paramref name="dragged"/> holds only the items that were on screen (one
    /// with nothing to show isn't); each takes the next shown slot that held one of them, and the rest stay put.</summary>
    public ShellLayout WithFooterOrder(IReadOnlyList<string> dragged)
    {
        var moved = dragged.Where(FooterItems.Known).Distinct(StringComparer.Ordinal).ToList();
        var shown = FooterShown;
        var queue = new Queue<string>(moved.Where(shown.Contains));
        var order = shown.Select(id => moved.Contains(id) && queue.Count > 0 ? queue.Dequeue() : id).ToList();
        return this with { Footer = [.. order] };
    }

    /// <summary>Colours the person picked for chats (Appearance in a chat's menu), by <see cref="ColorKey"/>. Kept on
    /// this Mac only, as the reference client keeps its own.</summary>
    public System.Collections.Immutable.ImmutableDictionary<string, string> SessionColors { get; init; } =
        System.Collections.Immutable.ImmutableDictionary<string, string>.Empty;

    /// <summary>The 12 chat colours, every 30° round the wheel (the reference client's <c>PROFILE_SWATCHES</c>).</summary>
    public static readonly IReadOnlyList<string> Swatches = [.. Enumerable.Range(0, 12).Select(i => $"hsl({i * 30} 68% 58%)")];

    /// <summary>A chat's colour key: the same session id on two machines is two chats.</summary>
    public static string ColorKey(Tabs.SessionRef session) =>
        session.Gateway == Gateway.GatewayRegistry.LocalId ? $"{session.Profile}/{session.SessionId}" : $"{session.Gateway}/{session.Profile}/{session.SessionId}";

    public string? ColorOf(Tabs.SessionRef? session) =>
        session is not null && SessionColors.TryGetValue(ColorKey(session), out var color) ? color : null;

    /// <summary>Sets a chat's colour, or clears it with null.</summary>
    public ShellLayout WithSessionColor(Tabs.SessionRef session, string? color) => this with
    {
        SessionColors = color is null ? SessionColors.Remove(ColorKey(session)) : SessionColors.SetItem(ColorKey(session), color),
    };
}

/// <summary>Holds the <see cref="ShellLayout"/> and writes it on change (rare: a drag's end, a toggle).</summary>
public sealed class ShellLayoutStore(string? path = null)
{
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppInfo.Name, "layout.json");

    private ShellLayout _layout = Load(path);

    public event Action? Changed;

    public ShellLayout Layout => _layout;

    public void Update(Func<ShellLayout, ShellLayout> change)
    {
        var next = change(_layout);
        next = next.WithChatsWidth(next.ChatsWidth);
        if (next == _layout) return;
        _layout = next;
        Save();
        Changed?.Invoke();
    }

    private static ShellLayout Load(string? path)
    {
        try
        {
            if (path is not null && File.Exists(path) && JsonSerializer.Deserialize<ShellLayout>(File.ReadAllText(path)) is { } saved)
                return saved.WithChatsWidth(saved.ChatsWidth);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        return new ShellLayout();
    }

    private void Save()
    {
        if (path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(_layout));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
