using Mercury.Core.Plugin;

namespace Mercury.Core.Updates;

/// <summary>What the Updates window and the chats pane need to know about one machine's Hermes: <see cref="MachineUpdate"/> is the real
/// one; the model reads only these facts, so tests can hand it any state without driving a whole update.</summary>
public interface IHermesUpdateFacts
{
    string Id { get; }
    string Label { get; }
    MachineVersionStatus Version { get; }
    UpdateFlowState Flow { get; }
}

/// <summary>The one mark on a machine header in the chats pane.</summary>
public enum UpdateMarkKind { None, Available, Running, NeedsYou }

public sealed record UpdateMark(UpdateMarkKind Kind, string Tooltip)
{
    public static readonly UpdateMark None = new(UpdateMarkKind.None, "");
}

/// <summary>The at-most-one line under a machine header: a first plugin check (muted), a machine held back by the plugin, or one that needs the person.</summary>
public enum PaneLineKind { None, Checking, Blocked, NeedsYou }

public sealed record PaneLine(PaneLineKind Kind, string Text, string? Link)
{
    public static readonly PaneLine None = new(PaneLineKind.None, "", null);
}

/// <summary>What the chats pane draws for one machine: the header mark, the line under it, and whether its agents are left out (gated).</summary>
public sealed record MachinePaneView(UpdateMark Mark, PaneLine Line, bool HidesAgents)
{
    public static readonly MachinePaneView Quiet = new(UpdateMark.None, PaneLine.None, false);
}

/// <summary>The pane's Updates row: machines with anything update-related, and how many of them need the person. Hidden when none.</summary>
public sealed record PaneSummary(int Machines, int NeedsYou)
{
    public bool Visible => Machines > 0;

    public string NeedsYouText => $"{NeedsYou} needs you";

    public string Tooltip => Machines == 0 ? "" : $"{(Machines == 1 ? "1 machine has" : $"{Machines} machines have")} updates" + (NeedsYou > 0 ? $"; {NeedsYou} need{(NeedsYou == 1 ? "s" : "")} you" : "");
}

/// <summary>Sections sort needs-you first, then running, then pending; a finished one stays last while the window is open.</summary>
public enum SectionRank { NeedsYou, Running, Pending, Done }

public enum ItemKind { Checking, Needed, Running, NeedsYou, Done }

public enum StepState { Done, Now, Todo }

public sealed record ItemStep(StepState State, string Text, string? Detail = null);

/// <summary>The buttons an item can show; each is an action that already exists on <see cref="MachinePlugin"/> or <see cref="MachineUpdate"/>.</summary>
public enum ItemAction { Install, Update, TurnOn, RestartNow, CancelWait, RestartGateway, CheckAgain, Dismiss, UpdateHermes }

/// <summary>The Mercury plugin on one machine, as a window item. <see cref="UseFlow"/>: the plugin's own flow card (confirm, still-busy
/// question) is drawn instead of steps and buttons.</summary>
public sealed record PluginItem(MachinePlugin Plugin, ItemKind Kind, string Title, string? Detail, string? Problem,
    IReadOnlyList<ItemStep> Steps, IReadOnlyList<ItemAction> Actions, IReadOnlyList<PluginCopy> Agents, bool UseFlow);

/// <summary>Hermes on one machine, as a window item. <see cref="UseFlow"/>: the update's own flow (confirm, wait, progress, result) is drawn.</summary>
public sealed record HermesItem(IHermesUpdateFacts Update, ItemKind Kind, string Title, string? Detail, string? Note, string? Problem,
    IReadOnlyList<ItemAction> Actions, bool UseFlow);

/// <summary>One machine in the window.</summary>
public sealed record UpdateSection(string Id, string Label, bool IsLocal, SectionRank Rank, string Status, PluginItem? Plugin, HermesItem? Hermes)
{
    public bool NeedsYou => Rank == SectionRank.NeedsYou;

    public bool Running => Rank == SectionRank.Running;

    /// <summary>"this device" next to the name, unless the name already says it.</summary>
    public string? Tag => IsLocal && !string.Equals(Label, "This device", StringComparison.OrdinalIgnoreCase) ? "this device" : null;
}

/// <summary>The window's Update all: its button (two or more machines, one known out of date) and, while it runs, its summary.</summary>
public sealed record UpdateAllView(UpdateAllPhase Phase, int Offered, string? Summary, bool SummaryFailed, bool Resumed)
{
    public bool CanStart => Phase == UpdateAllPhase.None && Offered >= 2;

    public string Button => UpdatesWording.UpdateAll(Offered);
}

/// <summary>A plugin or Hermes update that finished, for the window to keep showing until it closes.</summary>
public sealed record DoneNote(string MachineId, string Kind, string Text)
{
    public const string PluginKind = "plugin", HermesKind = "hermes";
}

/// <summary>Everything the pane and the window show about updates, built from the machines' live state.</summary>
public sealed class UpdatesView
{
    internal UpdatesView(IReadOnlyList<UpdateSection> sections, IReadOnlyDictionary<string, MachinePaneView> panes, PaneSummary summary,
        UpdateAllView all, IReadOnlyList<DoneNote> done, IReadOnlySet<string> active, int checking = 0)
        => (Sections, _panes, Summary, UpdateAll, Done, Active, Checking) = (sections, panes, summary, all, done, active, checking);

    /// <summary>Machines with a plugin or Hermes check still in flight: until they answer, "up to date" isn't known.</summary>
    public int Checking { get; }

    private readonly IReadOnlyDictionary<string, MachinePaneView> _panes;

    public IReadOnlyList<UpdateSection> Sections { get; }

    public PaneSummary Summary { get; }

    public UpdateAllView UpdateAll { get; }

    /// <summary>Finished updates seen now; the window keeps the ones it watched run.</summary>
    internal IReadOnlyList<DoneNote> Done { get; }

    /// <summary>Keys (<c>machine/kind</c>) of what is running now.</summary>
    internal IReadOnlySet<string> Active { get; }

    public MachinePaneView Pane(string machineId) => _panes.GetValueOrDefault(machineId) ?? MachinePaneView.Quiet;

    public string HeaderCount => Sections.Count == 1 ? "1 machine" : $"{Sections.Count} machines";

    public UpdateSection? Section(string machineId) => Sections.FirstOrDefault(s => s.Id == machineId);
}

public static class UpdatesWording
{
    public static string UpdateAll(int machines) => $"Update all ({machines})";

    public const string Footer = "Updates keep going if you close this window. This device restarts last.";

    /// <summary>The window's status line: null when the sections say it all.</summary>
    public static string? CheckStatus(int checking, int sections) =>
        checking > 0 ? $"{(sections > 0 ? "Still checking" : "Checking")} {checking} machine{(checking == 1 ? "" : "s")}…"
        : sections == 0 ? "Everything is up to date." : null;

    public const string Checking = "Checking the Mercury plugin…";

    public const string Review = "Review…";

    public const string Fix = "Fix…";
}

/// <summary>
/// Builds the <see cref="UpdatesView"/>: which machines have anything update-related (a plugin gap, a plugin flow running or
/// needing the person, a Hermes update available, running or failed), in what order, with what status, the pane's mark, line and
/// count for each, and the window's items. Only reads <see cref="MachinePlugin"/>, <see cref="PluginUpdateAll"/> and the Hermes facts;
/// it changes nothing. Rules: <c>docs/mercury-plugin.md</c>.
/// </summary>
public static class UpdatesModel
{
    private enum P { None, Checking, Needed, Running, NeedsYou, Done }

    private enum H { None, Needed, Running, NeedsYou, Done }

    public static UpdatesView Build(IReadOnlyList<MachinePlugin> plugins, IEnumerable<IHermesUpdateFacts> hermes, PluginUpdateAll all,
        string localId = "local", IReadOnlyList<DoneNote>? sticky = null)
    {
        var hermesById = hermes.GroupBy(h => h.Id).ToDictionary(g => g.Key, g => g.First());
        var pluginById = plugins.GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First());
        var lines = all.Phase is UpdateAllPhase.Running or UpdateAllPhase.Finished ? all.Lines.ToDictionary(l => l.Id) : [];
        var ids = plugins.Select(p => p.Id).Concat(hermesById.Keys).Distinct().ToList();

        var panes = new Dictionary<string, MachinePaneView>();
        var sections = new List<(UpdateSection Section, int Order)>();
        var done = new List<DoneNote>();
        var active = new HashSet<string>();
        int counted = 0, needs = 0, checking = 0;
        for (var i = 0; i < ids.Count; i++)
        {
            var id = ids[i];
            var p = pluginById.GetValueOrDefault(id);
            var u = hermesById.GetValueOrDefault(id);
            var line = lines.GetValueOrDefault(id);
            var label = p?.Label ?? u!.Label;
            var isLocal = p?.IsLocal ?? id == localId;
            var ps = p is null ? P.None : StateOf(p);
            var hs = u is null ? H.None : StateOf(u);
            // An Update all that found the machine offline has nothing on the machine itself to say so: its line does.
            var offline = line is { Step: MachineStep.NeedsYou } && ps is P.None or P.Checking;
            if (offline) ps = P.NeedsYou;

            if (ps == P.Done) done.Add(new DoneNote(id, DoneNote.PluginKind, PluginWording.DoneText(p!)));
            if (hs == H.Done) done.Add(new DoneNote(id, DoneNote.HermesKind, HermesDoneText(u!)));
            if (ps == P.Running) active.Add(id + "/" + DoneNote.PluginKind);
            if (hs == H.Running) active.Add(id + "/" + DoneNote.HermesKind);

            if (p is { State: PluginState.Checking } or { Gate: PluginGate.Checking } || u is { Version.State: VersionState.Checking }) checking++;
            var isCounted = ps is P.Needed or P.Running or P.NeedsYou || hs is H.Needed or H.Running or H.NeedsYou;
            var needsYou = ps == P.NeedsYou || hs == H.NeedsYou;
            if (isCounted) counted++;
            if (needsYou) needs++;
            panes[id] = new MachinePaneView(MarkOf(p, ps, u, hs, offline), LineOf(p, ps, u, hs, offline), p is { Gate: not PluginGate.Open });

            var stickyPlugin = sticky?.FirstOrDefault(s => s.MachineId == id && s.Kind == DoneNote.PluginKind);
            var stickyHermes = sticky?.FirstOrDefault(s => s.MachineId == id && s.Kind == DoneNote.HermesKind);
            var pluginItem = p is not null && offline ? FromLine(p, line!)
                : p is not null && ps is not (P.None or P.Done) && (ps != P.Checking || line is not null) ? PluginItemOf(p, ps) : null;
            var hermesItem = u is not null && hs is not (H.None or H.Done) ? HermesItemOf(u, hs) : null;
            if (pluginItem is null && stickyPlugin is not null && p is not null) pluginItem = DoneItem(p, stickyPlugin.Text);
            if (hermesItem is null && stickyHermes is not null && u is not null) hermesItem = new HermesItem(u, ItemKind.Done, stickyHermes.Text, null, null, null, [], false);
            if (pluginItem is null && line is not null && p is not null) pluginItem = FromLine(p, line);
            if (pluginItem is null && hermesItem is null) continue;

            var kinds = new[] { pluginItem?.Kind, hermesItem?.Kind };
            var rank = kinds.Contains(ItemKind.NeedsYou) ? SectionRank.NeedsYou
                : kinds.Contains(ItemKind.Running) || kinds.Contains(ItemKind.Checking) ? SectionRank.Running
                : kinds.Contains(ItemKind.Needed) ? SectionRank.Pending
                : SectionRank.Done;
            sections.Add((new UpdateSection(id, label, isLocal, rank, StatusOf(rank, pluginItem, hermesItem), pluginItem, hermesItem), i));
        }

        var ordered = sections.OrderBy(s => s.Section.Rank).ThenBy(s => s.Section.IsLocal ? 0 : 1).ThenBy(s => s.Order).Select(s => s.Section).ToList();
        var allView = new UpdateAllView(all.Phase, all.Offered.Count, all.Phase == UpdateAllPhase.Finished ? all.Summary : null,
            all.Phase == UpdateAllPhase.Finished && all.Lines.Any(l => l.Step != MachineStep.Done), all.Resumed);
        return new UpdatesView(ordered, panes, new PaneSummary(counted, needs), allView, done, active, checking);
    }

    private static P StateOf(MachinePlugin p)
    {
        // A phase is one value, so the needs-you phases (platform down, failed, still busy) never meet a running one.
        if (p.Phase is PluginPhase.Installing or PluginPhase.WaitingForIdle or PluginPhase.Restarting or PluginPhase.CheckingGateway) return P.Running;
        if (PluginWording.NeedsYou(p) is not null || p.Settled == PluginState.Failed) return P.NeedsYou;
        if (p.Settled is PluginState.NotInstalled or PluginState.Outdated or PluginState.TurnedOff) return P.Needed;
        if (p.Gate == PluginGate.Checking) return P.Checking;
        return p.Phase == PluginPhase.Done ? P.Done : P.None;
    }

    private static H StateOf(IHermesUpdateFacts u)
    {
        var flow = u.Flow;
        if (flow.Busy) return H.Running;
        if (flow.Phase == UpdatePhase.Failed || flow is { Phase: UpdatePhase.Done, Note: not null }) return H.NeedsYou;
        if (flow.Phase == UpdatePhase.Confirm) return H.Needed;
        if (u.Version.State == VersionState.TooOld) return H.NeedsYou;
        if (u.Version.State == VersionState.Available) return H.Needed;
        return flow.Phase is UpdatePhase.Done or UpdatePhase.Cancelled ? H.Done : H.None;
    }

    private static string HermesDoneText(IHermesUpdateFacts u) => u.Flow.Phase == UpdatePhase.Cancelled ? UpdateWording.Cancelled
        : u.Flow.Warnings ? UpdateWording.UpdatedWithWarnings(u.Flow.Version)
        : u.Flow.Version is { } to ? $"Updated to v{to}" : "Update finished";

    // ----- the pane: one mark, one line -----

    private static string PluginNeed(MachinePlugin p) => p.Settled switch
    {
        PluginState.NotInstalled => "Needs the Mercury plugin",
        PluginState.TurnedOff => "Needs the Mercury plugin turned on",
        _ => "Needs the Mercury plugin update",
    };

    private static string PluginMarkNeed(MachinePlugin p) => p.Settled switch
    {
        PluginState.NotInstalled => "Mercury plugin needed",
        PluginState.TurnedOff => "Mercury plugin needs turning on",
        _ => "Mercury plugin update needed",
    };

    private const string OfflineReason = "offline, so its plugin wasn't updated";

    private static string PluginReason(MachinePlugin p) => PluginWording.NeedsYou(p) ?? p.Error ?? "the update failed";

    private static string HermesReason(IHermesUpdateFacts u) => u.Flow.Phase switch
    {
        UpdatePhase.Failed => u.Flow.Error is { Length: > 0 } why ? $"{UpdateWording.Failed}: {why}" : UpdateWording.Failed,
        UpdatePhase.Done => u.Flow.Note ?? UpdateWording.Failed,
        _ => u.Version.Tooltip(u.Label) ?? UpdateWording.Failed,
    };

    private static string PluginRunning(MachinePlugin p) => p.Phase switch
    {
        PluginPhase.Installing => "writing it to each agent",
        PluginPhase.WaitingForIdle when p.Holding => "waiting for the other machines to finish installing",
        PluginPhase.WaitingForIdle => "waiting for agents to finish",
        PluginPhase.Restarting => "restarting the gateway",
        _ => "checking the gateway came back",
    };

    private static string HermesRunning(IHermesUpdateFacts u) =>
        u.Flow.Waiting ? UpdateWording.WaitSummary(u.Flow.Running) : u.Flow.Phase == UpdatePhase.Reconnecting ? UpdateWording.Restarting : "Updating Hermes…";

    private static UpdateMark MarkOf(MachinePlugin? p, P ps, IHermesUpdateFacts? u, H hs, bool offline)
    {
        if (ps == P.NeedsYou) return new(UpdateMarkKind.NeedsYou, "Needs you: " + (offline ? OfflineReason : PluginReason(p!)));
        if (hs == H.NeedsYou) return new(UpdateMarkKind.NeedsYou, u!.Version.State == VersionState.TooOld && u.Flow.Phase != UpdatePhase.Failed ? HermesReason(u) : "Needs you: " + HermesReason(u));
        if (ps == P.Running) return new(UpdateMarkKind.Running, "Updating the Mercury plugin: " + PluginRunning(p!));
        if (hs == H.Running) return new(UpdateMarkKind.Running, HermesRunning(u!));
        var needs = new List<string>();
        if (ps == P.Needed) needs.Add(PluginMarkNeed(p!));
        if (hs == H.Needed) needs.Add(u!.Version.Tooltip(u.Label) ?? UpdateWording.UpdateAvailable);
        if (needs.Count == 0) return UpdateMark.None;
        var text = string.Join(" · ", needs);
        return new(UpdateMarkKind.Available, char.ToUpperInvariant(text[0]) + text[1..]);
    }

    private static PaneLine LineOf(MachinePlugin? p, P ps, IHermesUpdateFacts? u, H hs, bool offline)
    {
        if (ps == P.NeedsYou) return new(PaneLineKind.NeedsYou, offline ? OfflineReason : PluginReason(p!), UpdatesWording.Fix);
        if (hs == H.NeedsYou) return new(PaneLineKind.NeedsYou, HermesReason(u!), UpdatesWording.Fix);
        if (p is { Gate: PluginGate.Blocked })
            return new(PaneLineKind.Blocked, ps == P.Running ? "Updating the Mercury plugin…" : PluginNeed(p), UpdatesWording.Review);
        if (p is { Gate: PluginGate.Checking })
            return new(PaneLineKind.Checking, p.Slow ? $"{UpdatesWording.Checking} slow to answer, try {p.Try} of {p.SlowTries}" : UpdatesWording.Checking, null);
        return PaneLine.None;
    }

    // ----- the window: items -----

    private static string StatusOf(SectionRank rank, PluginItem? plugin, HermesItem? hermes) => rank switch
    {
        SectionRank.NeedsYou => "Needs you",
        SectionRank.Running => plugin?.Kind == ItemKind.Checking && hermes is null ? "Checking…" : "Updating",
        SectionRank.Pending => (plugin, hermes) switch
        {
            ({ }, { }) => "Plugin and Hermes updates",
            ({ }, null) => "Plugin needed",
            _ => "Update available",
        },
        _ => plugin is { Title: "Mercury plugin is already current" } ? "Already current" : "Updated",
    };

    private static ItemAction NeedAction(MachinePlugin p) => PluginWording.Action(p) switch
    {
        "Update" => ItemAction.Update,
        "Install" => ItemAction.Install,
        _ => ItemAction.TurnOn,
    };

    private static string Agents(int count) => count == 1 ? "1 agent" : $"{count} agents";

    private static string NeededTitle(MachinePlugin p) => p.Pending.Any(c => c.GapFor(p.Bundled) == PluginGap.Outdated)
        ? $"Mercury plugin v{p.Installed} → v{p.Bundled}"
        : p.Settled == PluginState.TurnedOff ? $"Mercury plugin v{p.Bundled} (turned off)" : $"Mercury plugin v{p.Bundled} (not installed)";

    private static string InstalledTitle(MachinePlugin p) => $"Mercury plugin v{p.Bundled} installed";

    private static PluginItem DoneItem(MachinePlugin p, string text) => new(p, ItemKind.Done, text, null, null, [], [], [], false);

    private static PluginItem? FromLine(MachinePlugin p, MachineStepLine line) => line.Step switch
    {
        MachineStep.Done when line.Text == "Already current" => new(p, ItemKind.Done, "Mercury plugin is already current", null, null, [], [], [], false),
        MachineStep.Done => DoneItem(p, $"Plugin v{p.Bundled} installed"),
        MachineStep.NeedsYou => new(p, ItemKind.NeedsYou, "Mercury plugin", null, $"{p.Label} was offline, so its plugin wasn't updated. Check again once it's back.", [], [ItemAction.CheckAgain], [], false),
        MachineStep.Checking or MachineStep.Queued => new(p, ItemKind.Checking, UpdatesWording.Checking, null, null, [], [], [], false),
        _ => null,
    };

    private static PluginItem PluginItemOf(MachinePlugin p, P state)
    {
        var agents = p.Pending;
        switch (state)
        {
            case P.Checking:
                return new(p, ItemKind.Checking, UpdatesWording.Checking, p.Slow ? $"Slow to answer, try {p.Try} of {p.SlowTries}." : null, null, [], [], [], false);
            case P.Needed:
            {
                // The card is the confirm: its button installs. A confirm opened elsewhere (Settings) is shown as it is.
                var detail = $"{Agents(agents.Count)} · {PluginWording.ConfirmRestart(p) ?? "Its agents stay unavailable until it's in."}";
                return new(p, ItemKind.Needed, NeededTitle(p), detail, null, [], p.Phase == PluginPhase.Confirm ? [] : [NeedAction(p)], agents, p.Phase == PluginPhase.Confirm);
            }
            case P.Running:
                return new(p, ItemKind.Running, RunningTitle(p), null, null, StepsOf(p), p.Phase == PluginPhase.WaitingForIdle && !p.Holding ? [ItemAction.RestartNow, ItemAction.CancelWait] : [], [], false);
            default:
                return NeedsYouItem(p);
        }
    }

    // Once installed the old version is gone from the re-read, and the steps say what happened.
    private static string RunningTitle(MachinePlugin p) => p.Phase == PluginPhase.Installing ? NeededTitle(p) : $"Mercury plugin v{p.Bundled}";

    private static IReadOnlyList<ItemStep> StepsOf(MachinePlugin p)
    {
        var restarts = p.Phase != PluginPhase.Installing || p.Pending.Any(c => c.GapFor(p.Bundled) == PluginGap.Outdated);
        if (p.Phase == PluginPhase.Installing)
        {
            var installing = new ItemStep(StepState.Now, $"Installing on {Agents(p.Pending.Count)}…");
            return restarts ? [installing, new(StepState.Todo, "Restart the gateway once nothing is running"), new(StepState.Todo, "Check the gateway came back")] : [installing];
        }
        var installed = new ItemStep(StepState.Done, $"Installed on {Agents(p.Written.Count)}");
        return p.Phase switch
        {
            PluginPhase.WaitingForIdle => [installed, new(StepState.Now,
                p.Holding ? "Waiting for the other machines to finish installing, then restarting"
                : p.Work is null ? "Checking whether agents are working, then restarting" : "Waiting for agents to finish, then restarting",
                p.Work is { } work && !p.Holding ? PluginWording.WorkDetail(work) : null), new(StepState.Todo, "Check the gateway came back")],
            PluginPhase.Restarting => [installed, new(StepState.Now, p.Progress ?? "Restarting the gateway"), new(StepState.Todo, "Check the gateway came back")],
            _ => [installed, new(StepState.Done, "Restarted the gateway"), new(StepState.Now, "Checking the gateway came back")],
        };
    }

    private static PluginItem NeedsYouItem(MachinePlugin p)
    {
        var pending = p.Pending.Count > 0;
        switch (p.Phase)
        {
            case PluginPhase.StillBusy:
                return new(p, ItemKind.NeedsYou, InstalledTitle(p), null, null, [], [], [], true);
            case PluginPhase.PlatformDown:
                return new(p, ItemKind.NeedsYou, InstalledTitle(p), null, PluginWording.PlatformDown(p) + ". Mercury retried once.", [], [ItemAction.RestartGateway], [], false);
            case PluginPhase.Failed:
                return new(p, ItemKind.NeedsYou, pending ? NeededTitle(p) : InstalledTitle(p), null, p.Error ?? "The install failed.", [],
                    pending ? [NeedAction(p), ItemAction.Dismiss] : [ItemAction.Dismiss], p.Pending, false);
        }
        if (p.Settled == PluginState.Failed && PluginWording.NeedsYou(p) is null)
            return new(p, ItemKind.NeedsYou, "Mercury plugin", null, p.Error ?? "The plugin couldn't be read.", [], [ItemAction.CheckAgain], [], false);
        // The restart an install owes: held for the person (no service to bring the gateway back) or skipped.
        var problem = p.RestartPlan switch
        {
            RestartPlan.NeedsService => PluginWording.NeedsService(p.Label),
            RestartPlan.Unknown => PluginWording.UnknownService(p.Label),
            _ => p.RestartNote ?? PluginWording.RestartNote(p.Label),
        };
        var canRestart = p.RestartPlan is not (RestartPlan.NeedsService or RestartPlan.Unknown);
        return new(p, ItemKind.NeedsYou, InstalledTitle(p), null, problem, [], canRestart ? [ItemAction.RestartGateway] : [], [], false);
    }

    private static HermesItem HermesItemOf(IHermesUpdateFacts u, H state)
    {
        var v = u.Version;
        var move = v.Current is { } cur ? (v.Latest is { } to ? $"Hermes v{cur} → v{to}" : $"Hermes v{cur}") : "Hermes";
        var detail = string.Join(" · ", new[]
        {
            v.Channel is { Length: > 0 } ch ? UpdateWording.ChannelLabel(ch) : null,
            v.Behind is > 0 and var behind ? $"{behind} commit{(behind == 1 ? "" : "s")} behind" : null,
        }.OfType<string>());
        var info = detail.Length == 0 ? null : detail;
        switch (state)
        {
            case H.Running:
                return new(u, ItemKind.Running, move, info, null, null, [], true);
            case H.NeedsYou when v.State == VersionState.TooOld && u.Flow.Phase is not (UpdatePhase.Failed or UpdatePhase.Done):
                return new(u, ItemKind.NeedsYou, move, null, null, v.Command is { } run ? $"{v.Tooltip(u.Label)}. Run {run} on that machine." : v.Tooltip(u.Label), [], false);
            case H.NeedsYou:
                return new(u, ItemKind.NeedsYou, move, info, null, null, [], true);
            default:
                var confirm = u.Flow.Phase == UpdatePhase.Confirm;
                return new(u, ItemKind.Needed, move, info, UpdateWording.ConfirmDescription, null, confirm ? [] : [ItemAction.UpdateHermes], confirm);
        }
    }
}
