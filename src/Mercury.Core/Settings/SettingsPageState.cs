namespace Mercury.Core.Settings;

/// <summary>What the right side shows: one area's panels, or (while searching) every area with a matching row.</summary>
public sealed record SettingsSection(SettingsArea Area, IReadOnlyList<SettingsPanel> Panels);

/// <summary>A row's last write: running, done (the brief "Saved"), or refused with the reason shown on the row.</summary>
public enum RowState { Saving, Saved, Failed }

public sealed record RowStatus(RowState State, string? Error = null, int Ticket = 0);

/// <summary>
/// A settings page's state (the app's Settings page, or one agent's page): which area is shown, the search, and each
/// row's write status. Every control writes at once (the reference client's behaviour); <see cref="RunAsync"/> marks
/// the row saving, then saved, or failed with the reason while the caller reverts the control.
/// </summary>
public sealed class SettingsPageState(IReadOnlyList<SettingsArea> areas)
{
    private readonly Dictionary<string, RowStatus> _rows = new(StringComparer.Ordinal);
    private int _tickets;

    /// <summary>The app's Settings page.</summary>
    public SettingsPageState() : this(SettingsCatalog.Areas) { }

    public event Action? Changed;

    /// <summary>The areas this page's rail lists.</summary>
    public IReadOnlyList<SettingsArea> Areas { get; } = areas;

    public string Area { get; private set; } = areas[0].Key;

    public string Query { get; private set; } = "";

    public bool Searching => Query.Trim().Length > 0;

    /// <summary>How long a row says "Saved" before going quiet.</summary>
    public static readonly TimeSpan SavedFor = TimeSpan.FromSeconds(2);

    /// <summary>Shows an area; picking one ends a search. An unknown key changes nothing.</summary>
    public void Show(string area)
    {
        if (Find(area) is null || (area == Area && !Searching)) return;
        (Area, Query) = (area, "");
        Changed?.Invoke();
    }

    /// <summary>The machine the page should scroll to once it shows (set by a menu outside the page).</summary>
    public string? PendingMachine { get; private set; }

    /// <summary>Shows the Machines area (ending a search) and asks the page to bring <paramref name="machine"/>'s version row into view.</summary>
    public void OpenMachine(string machine)
    {
        (Area, Query, PendingMachine) = ("machines", "", machine);
        Changed?.Invoke();
    }

    public string? TakePendingMachine()
    {
        var machine = PendingMachine;
        PendingMachine = null;
        return machine;
    }

    public void Search(string text)
    {
        if (text == Query) return;
        Query = text;
        Changed?.Invoke();
    }

    /// <summary>The sections to draw: the shown area whole, or each area's panels and rows that match the search.</summary>
    public IReadOnlyList<SettingsSection> Sections() => Searching
        ? SettingsSearch.Filter(Areas, Query)
        : [new SettingsSection(Find(Area)!, Find(Area)!.Panels)];

    private SettingsArea? Find(string key) => Areas.FirstOrDefault(a => a.Key == key);

    public RowStatus? StatusOf(string row) => _rows.GetValueOrDefault(row);

    /// <summary>Runs one row's write. On success the row says Saved (until <see cref="Expire"/> with the returned
    /// ticket); on a refusal it shows the reason and <paramref name="revert"/> puts the control back. True when saved.</summary>
    public async Task<bool> RunAsync(string row, Func<Task> write, Action? revert = null)
    {
        var ticket = ++_tickets;
        _rows[row] = new RowStatus(RowState.Saving, Ticket: ticket);
        Changed?.Invoke();
        try
        {
            // No ConfigureAwait(false): the revert and Changed run on the caller's (the renderer's) context.
            await write();
        }
        catch (Exception e) when (IsRefusal(e))
        {
            revert?.Invoke();
            if (_rows.GetValueOrDefault(row)?.Ticket == ticket) _rows[row] = new RowStatus(RowState.Failed, Reason(e), ticket);
            Changed?.Invoke();
            return false;
        }
        if (_rows.GetValueOrDefault(row)?.Ticket == ticket) _rows[row] = new RowStatus(RowState.Saved, Ticket: ticket);
        Changed?.Invoke();
        return true;
    }

    /// <summary>The "Saved" of write <paramref name="ticket"/> goes quiet; a later write on the row keeps its own status.</summary>
    public void Expire(string row, int ticket)
    {
        if (_rows.GetValueOrDefault(row) is not { State: RowState.Saved } status || status.Ticket != ticket) return;
        _rows.Remove(row);
        Changed?.Invoke();
    }

    /// <summary>The person waved a row's message away (Cancel on a model warning).</summary>
    public void Dismiss(string row)
    {
        if (_rows.Remove(row)) Changed?.Invoke();
    }

    /// <summary>A refusal the page shows on the row; anything else is a bug and keeps propagating.</summary>
    public static bool IsRefusal(Exception e) =>
        e is Gateway.GatewayRpcException or Gateway.GatewayConnectException or Gateway.GatewayDisconnectedException
            or HttpRequestException or TaskCanceledException or SettingInputException;

    /// <summary>What a refused write says on its row.</summary>
    public static string Reason(Exception e) => e is SettingInputException input ? input.Message : $"Couldn't save: {Why(e)}";

    /// <summary>Why a request failed, in a few words (a read's "Couldn't load: …" uses it too).</summary>
    public static string Why(Exception e) => e switch
    {
        Gateway.GatewayRpcException rpc => rpc.Reason,
        SettingInputException input => input.Message,
        TaskCanceledException => "the machine didn't answer in time.",
        _ => "the machine can't be reached.",
    };
}

/// <summary>What was typed can't be saved (out of range, not a number); the message says what can.</summary>
public sealed class SettingInputException(string message) : Exception(message);

/// <summary>The search box: rows whose label, note, panel or area title hold every word typed.</summary>
public static class SettingsSearch
{
    public static IReadOnlyList<SettingsSection> Filter(IReadOnlyList<SettingsArea> areas, string query)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var sections = new List<SettingsSection>();
        foreach (var area in areas)
        {
            var panels = new List<SettingsPanel>();
            foreach (var panel in area.Panels)
            {
                var rows = panel.Rows.Where(r => Matches(words, area.Title, panel.Title, r.Label, r.Note, r.Keywords)).ToList();
                if (rows.Count > 0) panels.Add(panel with { Rows = rows });
            }
            if (panels.Count > 0) sections.Add(new SettingsSection(area, panels));
        }
        return sections;
    }

    /// <summary>How many rows a search found, for the count beside the box.</summary>
    public static int Count(IReadOnlyList<SettingsSection> sections) => sections.Sum(s => s.Panels.Sum(p => p.Rows.Count));

    private static bool Matches(string[] words, params string?[] texts)
    {
        var text = string.Join(' ', texts);
        return words.All(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));
    }
}
