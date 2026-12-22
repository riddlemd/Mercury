using Mercury.Core.Chat;
using Mercury.Core.ChatItems;

namespace Mercury.Core.Library;

/// <summary>What the Library needs from a machine: an agent's recent chats and one chat's stored messages.</summary>
public interface ILibrarySource
{
    Task<IReadOnlyList<LibrarySession>> RecentAsync(string profile, int limit, CancellationToken ct);

    Task<IReadOnlyList<ChatMessage>> MessagesAsync(string profile, string sessionId, CancellationToken ct);
}

public sealed record LibraryProgress(int Done, int Total);

/// <param name="Read">Chats read this time.</param>
/// <param name="ListingFailed">No agent's list could be read, so nothing was changed.</param>
public sealed record LibraryReadResult(int Read, IReadOnlyList<string> FailedProfiles, bool ListingFailed, IReadOnlyList<LibraryChat> FailedChats);

/// <summary>Brings one machine's part of the <see cref="LibraryIndex"/> up to date, reading only the chats that moved.</summary>
public static class LibraryReader
{
    /// <summary>Chats read at once per machine.</summary>
    public const int Concurrency = 4;

    public static async Task<LibraryReadResult> RefreshAsync(string machine, IReadOnlyList<string> profiles, ILibrarySource source, LibraryIndex index,
        Action<LibraryProgress>? progress, Action? changed, CancellationToken ct)
    {
        // An agent roster that isn't there yet says nothing about the chats: leave what was read.
        if (profiles.Count == 0) return new(0, [], false, []);
        var listings = await Task.WhenAll(profiles.Select(async profile =>
        {
            try { return (Profile: profile, Rows: await source.RecentAsync(profile, LibraryIndex.MaxChats, ct).ConfigureAwait(false), Failed: false); }
            catch (Exception) when (!ct.IsCancellationRequested) { return (Profile: profile, Rows: [], Failed: true); }
        })).ConfigureAwait(false);
        var failedProfiles = listings.Where(l => l.Failed).Select(l => l.Profile).ToList();
        if (failedProfiles.Count == profiles.Count) return new(0, failedProfiles, true, []);

        var window = LibraryIndex.Window(listings.SelectMany(l => l.Rows.Select(r => new LibraryChat(new LibraryChatKey(machine, l.Profile, r.Id), r.Title, r.LastActive, r.MessageCount))));
        if (index.Retain(machine, window, failedProfiles.ToHashSet())) changed?.Invoke();

        var need = index.NeedReading(window);
        var done = 0;
        progress?.Invoke(new LibraryProgress(0, need.Count));
        var failedChats = new List<LibraryChat>();
        using var gate = new SemaphoreSlim(Concurrency);
        await Task.WhenAll(need.Select(async chat =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var messages = await source.MessagesAsync(chat.Key.Profile, chat.Key.SessionId, ct).ConfigureAwait(false);
                index.Set(chat, ChatItemsSnapshot.From(messages, DateTimeOffset.FromUnixTimeMilliseconds((long)(chat.LastActive * 1000))));
                changed?.Invoke();
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Its marker stays as it was, so the next refresh tries it again.
                lock (failedChats) failedChats.Add(chat);
            }
            finally
            {
                gate.Release();
                progress?.Invoke(new LibraryProgress(Interlocked.Increment(ref done), need.Count));
            }
        })).ConfigureAwait(false);
        return new(need.Count - failedChats.Count, failedProfiles, false, failedChats);
    }
}
