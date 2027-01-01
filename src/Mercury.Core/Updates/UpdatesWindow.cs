namespace Mercury.Core.Updates;

/// <summary>
/// The Updates window's own state: open or not, which machine it was opened at (to scroll to and outline), and the updates that
/// finished while it was open. A finished plugin or Hermes update stays in its section ("Plugin v0.7.1 installed") until the window
/// closes or the person dismisses the Update all summary; only what this window watched run is kept, so a result left from hours ago
/// never shows up on opening. <see cref="Refresh"/> must run on every change of the machines (it is what sees the update finish).
/// </summary>
public sealed class UpdatesWindow(Func<IReadOnlyList<DoneNote>, UpdatesView> build)
{
    private readonly Lock _lock = new();
    private readonly List<DoneNote> _sticky = [];
    private readonly HashSet<string> _running = [];
    private UpdatesView? _last;

    public bool IsOpen { get; private set; }

    /// <summary>The machine the window was opened at; its section is outlined. Null when opened from the Updates row.</summary>
    public string? Target { get; private set; }

    /// <summary>Counts each opening, so opening at another machine while open scrolls again.</summary>
    public int Revision { get; private set; }

    public event Action? Changed;

    public void Open(string? machineId = null)
    {
        lock (_lock)
        {
            (IsOpen, Target) = (true, machineId);
            Revision++;
        }
        Changed?.Invoke();
    }

    public void Close()
    {
        lock (_lock)
        {
            if (!IsOpen) return;
            (IsOpen, Target) = (false, null);
            _sticky.Clear();
            _running.Clear();
        }
        Changed?.Invoke();
    }

    /// <summary>The Update all summary was dismissed: the finished sections go. A result still on its machine (not yet cleared) must not
    /// bring its section back, so what was watched running is forgotten too.</summary>
    public void ClearDone()
    {
        lock (_lock) { _sticky.Clear(); _running.Clear(); }
        Changed?.Invoke();
    }

    public UpdatesView Refresh()
    {
        lock (_lock)
        {
            var view = build([.. _sticky]);
            if (!IsOpen) return _last = view;
            _running.UnionWith(view.Active);
            var changed = false;
            foreach (var done in view.Done.Where(d => _running.Contains(d.MachineId + "/" + d.Kind)))
            {
                var at = _sticky.FindIndex(s => s.MachineId == done.MachineId && s.Kind == done.Kind);
                if (at >= 0 && _sticky[at] == done) continue;
                if (at >= 0) _sticky[at] = done; else _sticky.Add(done);
                changed = true;
            }
            return _last = changed ? build([.. _sticky]) : view;
        }
    }

    /// <summary>The view as last built (for a render that follows a <see cref="Refresh"/>).</summary>
    public UpdatesView View => _last ?? Refresh();
}
