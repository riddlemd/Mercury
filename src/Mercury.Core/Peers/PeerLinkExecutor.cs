using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Mercury.Core.Peers;

public enum StepState { Pending, Running, Done, Failed, Skipped }

/// <summary>One step's state during a run. <paramref name="Detail"/> is a plain reason (never a value).</summary>
public sealed record PeerProgress(int Index, PeerStep Step, StepState State, string? Detail = null);

/// <summary>How a run ended: each step's last state, the read-back plan, and the first failure (null = every step done).</summary>
public sealed record PeerRunResult(IReadOnlyList<PeerProgress> Steps, PeerPlan? Verified, string? Problem)
{
    public bool Ok => Problem is null;
}

public enum PeerTestOutcome { Works, NoLink, NoKey, Unreachable, KeyRefused, NotServed, Failed }

public sealed record PeerTestResult(string From, string To, PeerTestOutcome Outcome, string Text);

/// <summary>Writes done through a peer link run end in this, with the reason in plain words.</summary>
public sealed class PeerStepException(string message) : Exception(message);

/// <summary>
/// Applies a <see cref="PeerPlan"/> through each machine's dashboard, one step at a time with progress, then re-reads every
/// machine (<paramref name="replan"/>) to verify. A target's key is revealed (or made) once per run and held only in this
/// run's memory. Also unlinks one direction and tests one the way <c>hermes peer</c> reads, never sending a message.
/// </summary>
public sealed class PeerLinkExecutor(Func<string, IPeerMachineApi?> api, IPeerProbe probe, Func<CancellationToken, Task<PeerPlan>> replan,
    Func<string>? newKey = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    private readonly Func<string> _newKey = newKey ?? NewKey;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    /// <summary>How long a restarted gateway gets for its api_server to answer, and how often it is asked.</summary>
    public TimeSpan RestartWait { get; init; } = TimeSpan.FromMinutes(2);

    public TimeSpan RestartPoll { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Holds Mercury's own socket to a machine out of its gateway restart (the argument is the machine's id); the hold ends when the
    /// step ends. A connect in the restart gap makes Hermes's session relay start a sessions-only gateway that blocks the full one.</summary>
    public Func<string, IDisposable?>? HoldReconnect { get; init; }

    /// <summary>32 random bytes as hex: what Hermes asks for in an API_SERVER_KEY (<c>openssl rand -hex 32</c>).</summary>
    public static string NewKey() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    public async Task<PeerRunResult> LinkAsync(PeerPlan plan, Action<PeerProgress>? progress = null, CancellationToken ct = default)
    {
        var states = plan.Steps.Select((s, i) => new PeerProgress(i, s, StepState.Pending)).ToArray();
        var keys = new Dictionary<string, string>();
        string? problem = null;
        PeerLog.Write("link", $"start steps={plan.Steps.Count}");
        for (var i = 0; i < states.Length; i++)
        {
            var step = plan.Steps[i];
            if (problem is not null)
            {
                states[i] = states[i] with { State = StepState.Skipped };
                continue;
            }
            Report(states[i] = states[i] with { State = StepState.Running });
            try
            {
                await RunAsync(plan, step, keys, ct).ConfigureAwait(false);
                Report(states[i] = states[i] with { State = StepState.Done });
            }
            catch (Exception e) when (e is PeerStepException || PeerStateReader.IsTransient(e))
            {
                problem = $"{step.Machine}: {step.Text}: {e.Message}";
                Report(states[i] = states[i] with { State = StepState.Failed, Detail = e.Message });
            }
        }
        keys.Clear();
        var verified = await VerifyAsync(ct).ConfigureAwait(false);
        PeerLog.Write("link", problem is null ? $"done verified={(verified?.AllLinked == true ? "all-linked" : "not-all-linked")}" : "failed");
        return new PeerRunResult(states, verified, problem);

        void Report(PeerProgress p)
        {
            PeerLog.Write(p.Step.Machine, $"{p.Step.Kind} {p.State}" + (p.Detail is null ? "" : $" {p.Detail}"));
            progress?.Invoke(p);
        }
    }

    private async Task RunAsync(PeerPlan plan, PeerStep step, Dictionary<string, string> keys, CancellationToken ct)
    {
        var machine = Api(step.HostId, step.Machine);
        switch (step.Kind)
        {
            case PeerStepKind.CreateServerKey:
                var made = _newKey();
                await machine.SetEnvAsync(PeerNames.ServerKey, made, null, ct).ConfigureAwait(false);
                keys[step.HostId] = made;
                break;
            case PeerStepKind.OpenServer:
                await machine.SetEnvAsync(PeerNames.ServerHost, step.Value ?? "0.0.0.0", null, ct).ConfigureAwait(false);
                break;
            case PeerStepKind.ShareServerKey:
                await machine.SetEnvAsync(PeerNames.ServerKey, await KeyOfAsync(plan, step.HostId, keys, ct).ConfigureAwait(false), step.Profile, ct).ConfigureAwait(false);
                break;
            case PeerStepKind.AddPeer:
                var entry = new JsonObject { ["url"] = step.Url, ["note"] = PeerNames.Note };
                await machine.MergeConfigAsync(new JsonObject { ["bot_peers"] = new JsonObject { [step.Peer!] = entry } }, ct).ConfigureAwait(false);
                break;
            case PeerStepKind.StorePeerKey:
                await machine.SetEnvAsync(PeerNames.KeyVar(step.Peer!), await KeyOfAsync(plan, step.PeerHostId!, keys, ct).ConfigureAwait(false), null, ct).ConfigureAwait(false);
                break;
            case PeerStepKind.RestartGateway:
                using (HoldReconnect?.Invoke(step.HostId))
                {
                await machine.RestartGatewayAsync(ct).ConfigureAwait(false);
                if (step.Url is { } url) await WaitForHealthAsync(step.Machine, url, ct).ConfigureAwait(false);
                }
                break;
        }
    }

    private async Task WaitForHealthAsync(string machine, string url, CancellationToken ct)
    {
        var tries = (int)(RestartWait / RestartPoll) + 1;
        for (var i = 0; i < tries; i++)
        {
            if (await probe.HealthAsync(url, ct).ConfigureAwait(false)) return;
            await _delay(RestartPoll, ct).ConfigureAwait(false);
        }
        throw new PeerStepException($"{machine} restarted, but its API server didn't answer at {url} within {Minutes(RestartWait)}");
    }

    private static string Minutes(TimeSpan t) => t.TotalMinutes is var m && m == Math.Floor(m) ? $"{m:0} minute{(m == 1 ? "" : "s")}" : $"{t.TotalSeconds:0} s";

    // The target's root key: the one made earlier in this run, else read once from the target.
    private async Task<string> KeyOfAsync(PeerPlan plan, string hostId, Dictionary<string, string> keys, CancellationToken ct)
    {
        if (keys.TryGetValue(hostId, out var known)) return known;
        var label = plan.Machine(hostId)?.Label ?? hostId;
        var key = await PeerStateReader.RevealAsync(Api(hostId, label), PeerNames.ServerKey, null, _delay, label, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(key)) throw new PeerStepException($"{label} has no API server key to share");
        return keys[hostId] = key;
    }

    private IPeerMachineApi Api(string hostId, string label) => api(hostId) ?? throw new PeerStepException($"{label} isn't connected");

    private async Task<PeerPlan?> VerifyAsync(CancellationToken ct)
    {
        try { return await replan(ct).ConfigureAwait(false); }
        catch (Exception e) when (PeerStateReader.IsTransient(e)) { return null; }
    }

    /// <summary>Removes <paramref name="from"/>'s link to <paramref name="to"/>: the <c>bot_peers</c> entry (raw config edit)
    /// and the stored key. Nothing on <paramref name="to"/> changes.</summary>
    public async Task<PeerRunResult> UnlinkAsync(PeerMachine from, PeerMachine to, CancellationToken ct = default)
    {
        string? problem = null;
        try
        {
            var machine = Api(from.HostId, from.Label);
            var raw = await machine.RawConfigAsync(ct).ConfigureAwait(false);
            var edited = PeerConfigText.RemovePeer(raw, to.PeerName)
                ?? throw new PeerStepException($"{from.Label}'s config.yaml lists its peers in a form Mercury won't rewrite; remove '{to.PeerName}' there by hand");
            if (edited != raw) await machine.SetRawConfigAsync(edited, ct).ConfigureAwait(false);
            await machine.DeleteEnvAsync(PeerNames.KeyVar(to.PeerName), null, ct).ConfigureAwait(false);
            PeerLog.Write(from.Label, $"unlink {to.PeerName} done");
        }
        catch (Exception e) when (e is PeerStepException || PeerStateReader.IsTransient(e))
        {
            problem = e.Message;
            PeerLog.Write(from.Label, $"unlink {to.PeerName} failed {e.Message}");
        }
        return new PeerRunResult([], await VerifyAsync(ct).ConfigureAwait(false), problem);
    }

    /// <summary>
    /// Does what <paramref name="from"/>'s bots would do to find <paramref name="to"/>'s Bot Chat, from this Mac: the stored URL's
    /// <c>/health</c>, then the Bot Chat lookup with the stored key for each member agent. A read only; nothing is sent.
    /// </summary>
    public async Task<PeerTestResult> TestAsync(PeerMachine from, PeerMachine to, CancellationToken ct = default)
    {
        PeerTestResult Result(PeerTestOutcome outcome, string text)
        {
            PeerLog.Write(from.Label, $"test {to.PeerName} {outcome}");
            return new PeerTestResult(from.HostId, to.HostId, outcome, text);
        }
        try
        {
            var machine = Api(from.HostId, from.Label);
            var config = await machine.ConfigAsync(ct).ConfigureAwait(false);
            if (config?["bot_peers"]?[to.PeerName]?["url"] is not JsonValue v || !v.TryGetValue<string>(out var url) || url.Length == 0)
                return Result(PeerTestOutcome.NoLink, $"{from.Label} has no link to {to.Label}");
            var key = await PeerStateReader.RevealAsync(machine, PeerNames.KeyVar(to.PeerName), null, _delay, from.Label, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(key)) return Result(PeerTestOutcome.NoKey, $"{from.Label} has no key for {to.Label}");
            if (!await probe.HealthAsync(url, ct).ConfigureAwait(false))
                return Result(PeerTestOutcome.Unreachable, $"{to.Label} doesn't answer at {url} (checked from this Mac)");
            var profiles = to.Profiles.Count > 0 ? to.Profiles : [PeerNames.RootProfile];
            foreach (var profile in profiles)
            {
                var answer = await probe.LookupAsync(url, PeerNames.IsRootProfile(profile) ? null : profile, key, ct).ConfigureAwait(false);
                switch (answer.Status)
                {
                    case 200: continue;
                    case 401 or 403: return Result(PeerTestOutcome.KeyRefused, $"{to.Label} refused the key {from.Label} holds for it ({profile})");
                    case 404 when answer.Code is "profile_unknown" or "profile_not_served":
                        return Result(PeerTestOutcome.NotServed, $"{to.Label} doesn't serve agent '{profile}' to peers");
                    case 0: return Result(PeerTestOutcome.Unreachable, $"{to.Label} doesn't answer at {url} (checked from this Mac)");
                    default: return Result(PeerTestOutcome.Failed, $"{to.Label} answered HTTP {answer.Status} for {profile}");
                }
            }
            return Result(PeerTestOutcome.Works, $"{from.Label} reaches {to.Label}: {string.Join(", ", profiles)} answered (checked from this Mac)");
        }
        catch (Exception e) when (e is PeerStepException || PeerStateReader.IsTransient(e))
        {
            return Result(PeerTestOutcome.Failed, e.Message);
        }
    }
}

/// <summary>One line per phase of a link, unlink or test (machine, step kind, outcome; never a value) for Mercury's log.</summary>
public static class PeerLog
{
    public sealed record Line(DateTimeOffset At, string Machine, string Event);

    /// <summary>Where lines go; null (the default, and in tests and headless runs) writes nothing.</summary>
    public static Action<Line>? Sink { get; set; }

    public static void Write(string machine, string evt) => Sink?.Invoke(new Line(DateTimeOffset.Now, machine, evt));

    /// <summary>Appends to <paramref name="path"/> (rolled to <c>.1</c> past <paramref name="maxBytes"/>).</summary>
    public static Action<Line> FileSink(string path, long maxBytes = 300_000)
    {
        var gate = new Lock();
        return line =>
        {
            var text = $"{line.At:yyyy-MM-ddTHH:mm:ss.fffzzz} machine={Clean(line.Machine)} {Clean(line.Event)}\n";
            lock (gate)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    if (File.Exists(path) && new FileInfo(path).Length > maxBytes) File.Move(path, path + ".1", overwrite: true);
                    File.AppendAllText(path, text);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        };
    }

    private static string Clean(string value) => value.Replace('\n', ' ').Replace('\r', ' ');
}
