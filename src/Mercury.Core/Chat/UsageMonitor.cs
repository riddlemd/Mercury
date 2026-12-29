using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Mercury.Core.Gateway;

namespace Mercury.Core.Chat;

/// <summary>
/// The latest plan limits per gateway (each machine has its own logins), read from <c>model.options</c>. A read, forced (a turn just spent some) or not, is
/// skipped while the last is younger than <see cref="ReadEvery"/>, so a burst of turns costs one request.
/// </summary>
public sealed class UsageMonitor(Func<string, IGatewayRpc?> channelFor, Func<DateTimeOffset>? clock = null, Func<TimeSpan, Task>? delay = null)
{
    /// <summary>The least time between two reads of a gateway, forced or not: each read makes Hermes poll the provider's
    /// rate-limited usage endpoint. Catch-up reads while a fetch is already running are the one exception.</summary>
    public static readonly TimeSpan ReadEvery = TimeSpan.FromMinutes(15);

    private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Func<TimeSpan, Task> _delay = delay ?? (d => Task.Delay(d));
    private readonly Lock _lock = new();
    private readonly ConcurrentDictionary<string, (IReadOnlyList<ProviderUsage> Usage, DateTimeOffset At)> _latest = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _asked = new();
    private readonly ConcurrentDictionary<string, Task> _inflight = new();

    /// <summary>Raised (on any thread) with the gateway whose limits were read anew.</summary>
    public event Action<string>? Changed;

    /// <summary>Hermes desktop's catch-up schedule: while the gateway still fetches a provider's usage in the
    /// background (<c>usage_pending</c>, or a login still <c>unknown</c>), read again after these waits, then give up
    /// until the next ordinary read.</summary>
    public static readonly TimeSpan[] CatchUpDelays = [.. new[] { 2, 3, 5, 8, 13 }.Select(s => TimeSpan.FromSeconds(s))];

    private readonly ConcurrentDictionary<string, int> _catchUps = new();
    private readonly ConcurrentDictionary<string, Task> _catchUpTask = new();

    /// <summary>Completes once no catch-up read is waiting or running for <paramref name="gateway"/> (tests).</summary>
    public async Task CatchUpIdleAsync(string gateway)
    {
        while (_catchUpTask.TryGetValue(gateway, out var task) && !task.IsCompleted) await task.ConfigureAwait(false);
    }

    public IReadOnlyList<ProviderUsage>? Get(string gateway) => _latest.TryGetValue(gateway, out var entry) ? entry.Usage : null;

    public Task RefreshAsync(string gateway, bool force = false)
    {
        lock (_lock)
        {
            if (_inflight.TryGetValue(gateway, out var running)) return running;
            var now = _now();
            if (_asked.TryGetValue(gateway, out var last) && now - last < ReadEvery) return Task.CompletedTask;
            if (channelFor(gateway) is not { } rpc) return Task.CompletedTask;
            _asked[gateway] = now;
            var read = ReadAsync(gateway, rpc, now);
            // A read that finished at once (a cached answer, a refusal) is not left behind to block the next one.
            if (!read.IsCompleted)
            {
                _inflight[gateway] = read;
                read.ContinueWith(_ => _inflight.TryRemove(new KeyValuePair<string, Task>(gateway, read)), TaskScheduler.Default);
            }
            return read;
        }
    }

    private async Task ReadAsync(string gateway, IGatewayRpc rpc, DateTimeOffset now)
    {
        try
        {
            var result = await rpc.RequestAsync("model.options", new JsonObject(), TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            _latest[gateway] = (Remember(gateway, AccountUsage.Parse(result), now), now);
            Changed?.Invoke(gateway);
            if (AccountUsage.Pending(result)) ScheduleCatchUp(gateway);
            else _catchUps.TryRemove(gateway, out _);
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException) { }
    }

    /// <summary>How long a remembered reading is shown (Hermes's <c>LAST_KNOWN_MAX_AGE_S</c>).</summary>
    public static readonly TimeSpan MemoryMaxAge = TimeSpan.FromHours(6);

    private readonly ConcurrentDictionary<string, (IReadOnlyList<UsageWindow> Windows, DateTimeOffset At)> _memory = new();

    /// <summary>Pooled logins report no windows once refreshes keep failing, and Hermes sends no <c>last_known</c> for a
    /// pool: so keep each login's last windows and hand them back, dated, while it is <c>unknown</c> or empty.
    /// A dead (<c>unavailable</c>) login or one gone from the listing gets nothing.</summary>
    private IReadOnlyList<ProviderUsage> Remember(string gateway, IReadOnlyList<ProviderUsage> read, DateTimeOffset now) =>
        [.. read.Select(p => p with { Accounts = [.. p.Accounts.Select(a => Remember($"{gateway}|{p.Slug}|{(string.IsNullOrEmpty(a.Id) ? a.Label : a.Id)}", a, now))] })];

    private UsageAccount Remember(string key, UsageAccount account, DateTimeOffset now)
    {
        if (account.Windows.Count > 0) { _memory[key] = (account.Windows, now); return account; }
        if (account.State is not ("unknown" or "ready") || !_memory.TryGetValue(key, out var kept) || now - kept.At >= MemoryMaxAge) return account;
        return account with { Remembered = new UsageLastKnown(kept.Windows, kept.At, kept.At + MemoryMaxAge, "failed", null, Remembered: true) };
    }

    private void ScheduleCatchUp(string gateway)
    {
        var n = _catchUps.AddOrUpdate(gateway, 1, (_, c) => c + 1);
        if (n <= CatchUpDelays.Length) _catchUpTask[gateway] = CatchUpAsync(gateway, CatchUpDelays[n - 1]);
    }

    private async Task CatchUpAsync(string gateway, TimeSpan wait)
    {
        await _delay(wait).ConfigureAwait(false);
        lock (_lock) _asked.TryRemove(gateway, out _);
        await RefreshAsync(gateway).ConfigureAwait(false);
    }
}
