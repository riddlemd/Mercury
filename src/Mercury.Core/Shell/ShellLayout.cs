using Mercury.Core.Peers;
using System.Text.Json;

namespace Mercury.Core.Shell;

public enum ShellSection { Chats, Agents, Skills, Schedules, Settings, Library }

/// <summary>The window's layout choices that survive a restart.</summary>
public sealed record ShellLayout
{
    public const int MinChatsWidth = 220;
    public const int MaxChatsWidth = 560;
    public const int DefaultChatsWidth = 288;

    public int ChatsWidth { get; init; } = DefaultChatsWidth;
    public bool ChatsCollapsed { get; init; }

    /// <summary>The preview pane's width and whether it is folded away; kept with the window like the chats panel's.</summary>
    public int PreviewWidth { get; init; } = Preview.PreviewPaneState.DefaultWidth;
    public bool PreviewCollapsed { get; init; } = true;
    public ShellSection Section { get; init; } = ShellSection.Chats;

    /// <summary>Profiles the user expanded (true) or collapsed (false) in the panel; absent ones follow <see cref="AutoExpand"/>.</summary>
    public System.Collections.Immutable.ImmutableDictionary<string, bool> ProfileExpansion { get; init; } =
        System.Collections.Immutable.ImmutableDictionary<string, bool>.Empty;

    /// <summary>Whether a profile's card is open: the user's choice, else open when it has a session from the last week.</summary>
    public bool IsExpanded(string profile, DateTimeOffset? newestActivity, DateTimeOffset now) =>
        ProfileExpansion.TryGetValue(profile, out var chosen) ? chosen : AutoExpand(newestActivity, now);

    public static bool AutoExpand(DateTimeOffset? newestActivity, DateTimeOffset now) =>
        newestActivity is { } t && now - t < TimeSpan.FromDays(7);

    /// <summary>The cards for these panel keys closed (the agent menu's "Collapse other agents").</summary>
    public ShellLayout WithAgentsCollapsed(IEnumerable<string> keys)
    {
        var expansion = ProfileExpansion;
        foreach (var key in keys) expansion = expansion.SetItem(key, false);
        return this with { ProfileExpansion = expansion };
    }

    /// <summary>Source groups (Matrix, Telegram, Automations, …) the person opened under an agent, by
    /// <see cref="SourceGroupKey"/>; every other group stays folded.</summary>
    public System.Collections.Immutable.ImmutableHashSet<string> OpenSourceGroups { get; init; } =
        System.Collections.Immutable.ImmutableHashSet<string>.Empty;

    /// <summary>A source group's key: the agent's panel key (bare on this device, <c>gateway/profile</c> on a remote,
    /// as <see cref="ProfileExpansion"/>) and the group.</summary>
    public static string SourceGroupKey(string profileKey, string group) => $"{profileKey}#{group}";

    public bool IsSourceGroupOpen(string key) => OpenSourceGroups.Contains(key);

    public ShellLayout ToggleSourceGroup(string key) => this with
    {
        OpenSourceGroups = OpenSourceGroups.Contains(key) ? OpenSourceGroups.Remove(key) : OpenSourceGroups.Add(key),
    };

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

    /// <summary>Model vendors (provider slugs) the user folded in the composer's model picker.</summary>
    public System.Collections.Immutable.ImmutableHashSet<string> CollapsedModelVendors { get; init; } =
        System.Collections.Immutable.ImmutableHashSet<string>.Empty;

    public ShellLayout ToggleModelVendor(string slug) => this with
    {
        CollapsedModelVendors = CollapsedModelVendors.Contains(slug) ? CollapsedModelVendors.Remove(slug) : CollapsedModelVendors.Add(slug),
    };

    /// <summary>Folded sections of the Scheduled jobs page: <c>m:&lt;machine&gt;</c> for a machine, <c>a:&lt;machine&gt;/&lt;agent&gt;</c> for an agent.</summary>
    public System.Collections.Immutable.ImmutableHashSet<string> CollapsedScheduleSections { get; init; } =
        System.Collections.Immutable.ImmutableHashSet<string>.Empty;

    public ShellLayout ToggleScheduleSection(string key) => this with
    {
        CollapsedScheduleSections = CollapsedScheduleSections.Contains(key) ? CollapsedScheduleSections.Remove(key) : CollapsedScheduleSections.Add(key),
    };

    /// <summary>Connections cards the person opened or folded by hand (<see cref="Peers.ConnectionCards.ChoiceKey"/> → open); the rest follow their default.</summary>
    public System.Collections.Immutable.ImmutableDictionary<string, bool> ConnectionCardChoices { get; init; } =
        System.Collections.Immutable.ImmutableDictionary<string, bool>.Empty;

    public ShellLayout SetConnectionCard(string key, bool open) => this with { ConnectionCardChoices = ConnectionCardChoices.SetItem(key, open) };

    /// <summary>What the person dismissed from an agent's problem notice: failed delivery ids (unique, so no machine is needed) and sign-in keys (which carry machine, agent, provider and state).</summary>
    public System.Collections.Immutable.ImmutableHashSet<string> DismissedDeliveries { get; init; } =
        System.Collections.Immutable.ImmutableHashSet<string>.Empty;

    public ShellLayout DismissDelivery(string deliveryId) => this with { DismissedDeliveries = DismissedDeliveries.Add(deliveryId) };

    /// <summary>Machine warnings the person asked to be reminded of later, by key, with the Unix time (seconds) they come back.</summary>
    public System.Collections.Immutable.ImmutableDictionary<string, long> SnoozedGatewayWarnings { get; init; } =
        System.Collections.Immutable.ImmutableDictionary<string, long>.Empty;

    /// <summary>Hides a machine warning for <paramref name="length"/> from <paramref name="now"/>; reminders already past are dropped so the file stays small.</summary>
    public ShellLayout SnoozeGatewayWarning(string key, DateTimeOffset now, TimeSpan length)
    {
        var kept = SnoozedGatewayWarnings.Where(p => p.Value > now.ToUnixTimeSeconds());
        return this with { SnoozedGatewayWarnings = System.Collections.Immutable.ImmutableDictionary.CreateRange(kept).SetItem(key, (now + length).ToUnixTimeSeconds()) };
    }

    public bool IsGatewayWarningSnoozed(string key, DateTimeOffset now) =>
        SnoozedGatewayWarnings.TryGetValue(key, out var until) && now.ToUnixTimeSeconds() < until;

    /// <summary>The person's collaboration-group defaults (Settings › Collab Groups).</summary>
    public Groups.CollabDefaults Collab { get; init; } = new();

    /// <summary>Which events show an OS notification and get the window's attention while it is in the background.</summary>
    public Attention.AttentionSettings Notifications { get; init; } = new();

    /// <summary>This Mercury's lasting id in the group store (a guid made on first need; see <see cref="Groups.Store.InstanceIdentity"/>).</summary>
    public string InstanceId { get; init; } = "";

    /// <summary>The name other Mercury instances see for this one; blank means <c>Mercury on &lt;this machine&gt;</c>.</summary>
    public string InstanceName { get; init; } = "";

    /// <summary>The list name of the chats panel's Collab Groups rows (a drag saves under it).</summary>
    public const string GroupsList = "groups";

    /// <summary>Group file keys (the file's name without <c>.md</c>) in the order the person dragged them; a group not in it
    /// goes after them.</summary>
    public System.Collections.Immutable.ImmutableList<string> GroupOrder { get; init; } = [];

    /// <summary>Saves a drag's result: exactly these keys, once each, so a group that no longer exists drops out.</summary>
    public ShellLayout WithGroupOrder(IEnumerable<string> keys) => this with { GroupOrder = [.. keys.Distinct(StringComparer.Ordinal)] };

    public ShellLayout WithChatsWidth(int width) => this with { ChatsWidth = Math.Clamp(width, MinChatsWidth, MaxChatsWidth) };

    /// <summary>Hand-picked orders from dragging in the chats panel, one per list: <see cref="DevicesList"/>, a machine's
    /// agents (<see cref="ProfilesList"/>), an agent's chats (<see cref="ChatsList"/>). A list never shown in an order
    /// keeps its natural one.</summary>
    public System.Collections.Immutable.ImmutableDictionary<string, System.Collections.Immutable.ImmutableList<string>> Orders { get; init; } =
        System.Collections.Immutable.ImmutableDictionary<string, System.Collections.Immutable.ImmutableList<string>>.Empty;

    public const string DevicesList = "devices";

    public static string ProfilesList(string device) => $"profiles:{device}";

    public static string ChatsList(string device, string profile) => $"chats:{device}/{profile}";

    /// <summary>A source group's own drag list: its chats reorder among themselves only.</summary>
    public static string SourceList(string device, string profile, string group) => $"{ChatsList(device, profile)}#{group}";

    /// <summary>Agent and chat folders the person closed (false) or opened (true) on this computer, by <see cref="FolderKey"/>: host and the
    /// folder's id (a guid, so the two kinds never clash), never its name. The folders themselves live on their machine; only this view state stays here.</summary>
    public System.Collections.Immutable.ImmutableDictionary<string, bool> FolderOpen { get; init; } =
        System.Collections.Immutable.ImmutableDictionary<string, bool>.Empty;

    public static string FolderKey(string device, string folderId) => $"{device}/{folderId}";

    /// <summary>A folder with no saved choice is open.</summary>
    public bool IsFolderOpen(string device, string folderId) => FolderOpen.GetValueOrDefault(FolderKey(device, folderId), true);

    public ShellLayout WithFolderOpen(string device, string folderId, bool open) => this with { FolderOpen = FolderOpen.SetItem(FolderKey(device, folderId), open) };

    /// <summary>Whether a Collab Group is open in the left pane. Unlike a folder, a group with no saved choice is closed: the
    /// pane lists groups compactly until the person looks inside one.</summary>
    public bool IsGroupOpen(string groupKey) => FolderOpen.GetValueOrDefault(GroupOpenKey(groupKey), false);

    public ShellLayout WithGroupOpen(string groupKey, bool open) => this with { FolderOpen = FolderOpen.SetItem(GroupOpenKey(groupKey), open) };

    // Shares the folders' open/closed setting; the prefix can't be a machine id, so a group never collides with a folder.
    private static string GroupOpenKey(string groupKey) => FolderKey("@group", groupKey);

    /// <summary>The drag list of a machine's folders (the ids reorder them).</summary>
    public static string FoldersList(string device) => $"folders:{device}";

    /// <summary>The drag list of one folder's agents, by folder id.</summary>
    public static string FolderList(string device, string folderId) => $"folder:{device}/{folderId}";

    public static string? ParseFoldersList(string list) => list.StartsWith("folders:", StringComparison.Ordinal) ? list["folders:".Length..] : null;

    public static (string Device, string FolderId)? ParseFolderList(string list)
    {
        if (!list.StartsWith("folder:", StringComparison.Ordinal)) return null;
        var rest = list["folder:".Length..];
        var at = rest.LastIndexOf('/');
        return at > 0 && at < rest.Length - 1 ? (rest[..at], rest[(at + 1)..]) : null;
    }

    /// <summary>The drag list of one agent's chat folders (the ids reorder them on the machine).</summary>
    public static string ChatFoldersList(string device, string profile) => $"chatfolders:{device}/{profile}";

    /// <summary>The drag list of one chat folder's chats; their order is this computer's view state, like the agent's other chats.</summary>
    public static string ChatFolderList(string device, string profile, string folderId) => $"chatfolder:{device}/{profile}/{folderId}";

    public static (string Device, string Profile)? ParseChatFoldersList(string list)
    {
        if (!list.StartsWith("chatfolders:", StringComparison.Ordinal)) return null;
        var rest = list["chatfolders:".Length..];
        var at = rest.IndexOf('/');
        return at > 0 && at < rest.Length - 1 ? (rest[..at], rest[(at + 1)..]) : null;
    }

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
        session.Gateway == Gateway.GatewayPool.LocalId ? $"{session.Profile}/{session.SessionId}" : $"{session.Gateway}/{session.Profile}/{session.SessionId}";

    public string? ColorOf(Tabs.SessionRef? session) =>
        session is not null && SessionColors.TryGetValue(ColorKey(session), out var color) ? color : null;

    /// <summary>Sets a chat's colour, or clears it with null.</summary>
    public ShellLayout WithSessionColor(Tabs.SessionRef session, string? color) => this with
    {
        SessionColors = color is null ? SessionColors.Remove(ColorKey(session)) : SessionColors.SetItem(ColorKey(session), color),
    };
}

/// <summary>Holds the <see cref="ShellLayout"/> and writes it on change (rare: a drag's end, a toggle).</summary>
public sealed class ShellLayoutStore(string? path = null, Action<string>? log = null)
{
    public static string DefaultPath => AppPaths.LayoutPath(null);

    private readonly Lock _gate = new();
    private ShellLayout _layout = Load(path);

    public event Action? Changed;

    public ShellLayout Layout => _layout;

    public void Update(Func<ShellLayout, ShellLayout> change)
    {
        // Two callers read-modify-write the same layout, so one change must not overwrite the other.
        lock (_gate)
        {
            var next = change(_layout);
            next = next.WithChatsWidth(next.ChatsWidth);
            if (next == _layout) return;
            _layout = next;
            Save();
        }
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

    private void Save() => Write(path, _layout, log);

    private static void Write(string? path, ShellLayout layout, Action<string>? log)
    {
        if (path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(layout));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            (log ?? (m => PeerLog.Write("layout", m)))($"layout write failed: {e.GetType().Name}: {e.Message}");
        }
    }
}
