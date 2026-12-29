using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Mercury.Core.Sessions;

/// <summary>
/// One machine's <c>model.options</c> answers per agent, reused for <see cref="MaxAge"/>. Every read makes Hermes poll the
/// provider's rate-limited usage endpoint, so the problem scan (every couple of minutes) must not ask each time. A failed
/// read is not kept; <see cref="Forget"/> drops everything so the next read is fresh (right after the person fixed a sign-in).
/// </summary>
public sealed class ModelOptionsCache(Func<DateTimeOffset>? clock = null)
{
    /// <summary>The same spacing as the footer's usage reads (<see cref="Chat.UsageMonitor.ReadEvery"/>).</summary>
    public static readonly TimeSpan MaxAge = Chat.UsageMonitor.ReadEvery;

    private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly ConcurrentDictionary<string, (JsonNode? Answer, DateTimeOffset At)> _kept = new();

    public async Task<JsonNode?> GetAsync(string profile, Func<CancellationToken, Task<JsonNode?>> read, CancellationToken ct)
    {
        if (_kept.TryGetValue(profile, out var kept) && _now() - kept.At < MaxAge) return kept.Answer;
        var answer = await read(ct).ConfigureAwait(false);
        _kept[profile] = (answer, _now());
        return answer;
    }

    /// <summary>Drops every kept answer: the next read of each agent goes to the machine.</summary>
    public void Forget() => _kept.Clear();
}
