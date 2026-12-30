namespace Mercury.Core.Agents;

public enum CreationState { Running, Done, Failed, Stopped }

/// <summary>
/// One agent being created on one machine. The create is a single request that the gateway answers when everything is
/// done, so it can't report phases: the step shown says what the machine is doing for this kind of create (copying a
/// source agent's settings and skills, or installing a blank agent's starter skills and plugins, which on a remote can
/// take a minute or more), the page ticks the elapsed time beside it, and the person may stop waiting at any point. A
/// stopped wait only abandons the answer: the machine may still finish, and the list then shows the agent.
/// </summary>
public sealed class AgentCreation(string gateway, string machine, string name, string? cloneFrom, string? cloneLabel, string? soul)
{
    private readonly CancellationTokenSource _stop = new();

    public string Gateway { get; } = gateway;

    public string Machine { get; } = machine;

    public string Name { get; } = name;

    public string? CloneFrom { get; } = cloneFrom;

    /// <summary>The folder (by id) the new agent goes into when it exists, or null for a loose one.</summary>
    public string? FolderId { get; init; }

    public DateTimeOffset Started { get; } = DateTimeOffset.Now;

    public CreationState State { get; private set; }

    /// <summary>What is happening now, in a few words ("Creating profile…").</summary>
    public string Step { get; private set; } = "Creating profile…";

    /// <summary>What the machine does for this kind of create, and how long that takes.</summary>
    public string Detail { get; private set; } = cloneFrom is null
        ? "Installing the starter skills and plugins. A blank agent can take a minute or more, longer on a remote."
        : $"Copying settings, skills and instructions from {cloneLabel ?? cloneFrom}. This usually takes a few seconds.";

    /// <summary>Why it failed, or what a stopped wait leaves open.</summary>
    public string? Error { get; private set; }

    public event Action? Changed;

    /// <summary>Gives up waiting for the machine's answer (no effect once it ended).</summary>
    public void Stop()
    {
        if (State == CreationState.Running) _stop.Cancel();
    }

    /// <summary>Runs the create, then <paramref name="refresh"/> (the machine's agent list and the chats panel's, read together).
    /// Ends in Done, Failed or Stopped; never throws a refusal.</summary>
    public async Task RunAsync(AgentsClient agents, Func<Task> refresh)
    {
        try
        {
            await agents.CreateAsync(Name, CloneFrom, soul, _stop.Token, step => Set(step, "Writing the instructions you gave it.")).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            Finish(CreationState.Stopped, $"Stopped waiting. “{Name}” may still finish on {Machine}; it will show in the list when it does.");
            await Refresh(refresh).ConfigureAwait(false);
            return;
        }
        catch (Exception e) when (Settings.SettingsPageState.IsRefusal(e))
        {
            Finish(CreationState.Failed, e switch
            {
                Gateway.GatewayRpcException rpc => rpc.Reason,
                TaskCanceledException => $"{Machine} didn't answer in time. “{Name}” may still appear in the list.",
                _ => "Failed to create agent",
            });
            await Refresh(refresh).ConfigureAwait(false);
            return;
        }
        catch (Exception e)
        {
            // Anything else (an unreadable answer, a cancellation we didn't ask for) still ends the run, so the name can be tried again.
            Finish(CreationState.Failed, e is OperationCanceledException ? $"{Machine} didn't answer in time. “{Name}” may still appear in the list." : $"Failed to create agent: {e.Message}");
            await Refresh(refresh).ConfigureAwait(false);
            return;
        }
        Set("Refreshing agents…", null);
        try { await Refresh(refresh).ConfigureAwait(false); }
        catch (Exception)
        {
            // The agent exists, so the run ends Done; the failure still goes to the caller (an add-member run fails on it).
            Finish(CreationState.Done, $"“{Name}” was created, but the agent list didn't refresh. Reopen the page to see it.");
            throw;
        }
        Finish(CreationState.Done, null);
    }

    // A list that can't be read right now must not turn a created agent into a failed create; the page reads it again later.
    private static async Task Refresh(Func<Task> refresh)
    {
        try { await refresh().ConfigureAwait(false); }
        catch (Exception e) when (Settings.SettingsPageState.IsRefusal(e)) { }
    }

    private void Set(string step, string? detail)
    {
        (Step, Detail) = (step, detail ?? Detail);
        Changed?.Invoke();
    }

    private void Finish(CreationState state, string? error)
    {
        (State, Error) = (state, error);
        Changed?.Invoke();
    }
}
