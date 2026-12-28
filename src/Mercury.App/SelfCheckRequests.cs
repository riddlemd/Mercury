using Mercury.Core.Groups;
using Mercury.Core.Groups.Requests;
using Mercury.Core.Groups.Store;
using Riftway;

namespace Mercury.App;

/// <summary>
/// The self-check's step for the confirm card of an agent's <c>collab_groups</c> request, on IN-MEMORY data only (one stand-in machine
/// holding a check group and two request files): the card names who asked and what will happen, nothing happens before a press, Decline
/// writes "declined", and Approve runs the existing Remove-from-group flow and writes "done".
/// </summary>
internal static class SelfCheckRequests
{
    private const string Key = "request-check";

    public static async Task RunAsync(BrowserWindow window, GroupsService groups, CollabRequestService requests,
        Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check)
    {
        var shots = Environment.GetEnvironmentVariable("MERCURY_CHECK_SHOTS");
        var host = GroupMembership.ShortHost(GroupsService.LocalNames[0]);
        using var world = new SelfCheckGroups(groups);
        try
        {
            var text = $"---\ngroup: Request Check\ngoal: Check the confirm card.\nmembers:\n  - profile: nearone\n    machine: {host}\n    reach: {host.ToLowerInvariant()}/nearone\n    agent_id: 0f8e4b2a-1111-4222-8333-000000000001\n  - profile: neartwo\n    machine: {host}\n    reach: {host.ToLowerInvariant()}/neartwo\n    agent_id: 0f8e4b2a-1111-4222-8333-000000000002\n---\n# Request Check\n";
            var problem = await world.PutAsync(Key, text).ConfigureAwait(false);
            var home = world.Local.Home;
            var made = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
            string File(string id, string kind, string args) =>
                $$"""{"version":1,"id":"{{id}}","kind":"{{kind}}","group":"Request Check","group_id":"","verified":true,"args":{{args}},"asker":{"profile":"helper","session_id":"s1","task_id":""},"created_at":"{{made}}"}""";
            world.Local.Put(CollabRequestFiles.Request(home, "cr-0000aaaa"), File("cr-0000aaaa", "add_member_new", $$"""{"machine":"{{host}}","name":"request-check-box","clone_from":"default"}"""));
            world.Local.Put(CollabRequestFiles.Request(home, "cr-0000bbbb"), File("cr-0000bbbb", "remove_member", $$"""{"member":"Near Two","profile":"neartwo","machine":"{{host}}"}"""));
            await requests.Engine.RefreshAsync().ConfigureAwait(false);

            var cards = await js("[...document.querySelectorAll('[data-collab-request]')].map(c => c.dataset.collabRequest + '=' + c.querySelector('[data-role=cr-what]').textContent.trim()).join(' | ')",
                v => v.Split(" | ").Length == 2, 100).ConfigureAwait(false);
            var who = await js("document.querySelector('[data-collab-request=cr-0000aaaa] [data-role=cr-who]')?.textContent.trim() ?? ''", v => v.Length > 0, 20).ConfigureAwait(false);
            check(problem is null && cards.Contains("cr-0000aaaa=Request Check: create a new agent “request-check-box” on This device (copied from default) and add it", StringComparison.Ordinal)
                && cards.Contains("cr-0000bbbb=Request Check: remove Near Two from the group (the agent is not deleted)", StringComparison.Ordinal) && who.StartsWith("helper on This device", StringComparison.Ordinal),
                $"two agent requests show as confirm cards naming who asked and what will happen in plain words ('{cards}', '{who}')");
            if (shots is not null) await SelfCheckConnections.ShotAsync(window, shots, "collab-request-card.png").ConfigureAwait(false);

            await Task.Delay(300).ConfigureAwait(false);
            check(world.Local.Read(CollabRequestFiles.Result(home, "cr-0000aaaa")) is null && world.Local.Read(CollabRequestFiles.Result(home, "cr-0000bbbb")) is null
                && world.Text(Key).Contains("neartwo", StringComparison.Ordinal),
                "nothing is answered or changed until the person presses a button (the cards never approve themselves)");

            await js(SelfCheckConnections.Wait("[data-collab-request=cr-0000aaaa] [data-choice=decline]"), v => v == "ok", 1).ConfigureAwait(false);
            var gone = await js("document.querySelector('[data-collab-request=cr-0000aaaa]') ? 'shown' : 'gone'", v => v == "gone", 100).ConfigureAwait(false);
            var declined = CollabRequestFiles.ParseResult(world.Local.Read(CollabRequestFiles.Result(home, "cr-0000aaaa")));
            check(gone == "gone" && declined?.State == CollabRequestState.Declined, $"Decline writes “declined” for the agent and the card goes ({declined?.State})");

            await js(SelfCheckConnections.Wait("[data-collab-request=cr-0000bbbb] [data-choice=approve]"), v => v == "ok", 1).ConfigureAwait(false);
            var finished = await js("document.querySelector('[data-collab-finished=cr-0000bbbb]')?.textContent.trim().replace(/\\s+/g, ' ') ?? ''", v => v.Length > 0, 100).ConfigureAwait(false);
            var done = CollabRequestFiles.ParseResult(world.Local.Read(CollabRequestFiles.Result(home, "cr-0000bbbb")));
            var after = world.Text(Key);
            check(done?.State == CollabRequestState.Done && finished.Contains($"Removed {host.ToLowerInvariant()}/neartwo from Request Check.", StringComparison.Ordinal)
                && !after.Contains("neartwo", StringComparison.Ordinal) && after.Contains("nearone", StringComparison.Ordinal),
                $"Approve runs the existing Remove from group, writes “done” and says so on the card ('{finished}', {done?.State})");
            await js(SelfCheckConnections.Wait("[data-collab-finished=cr-0000bbbb] [data-choice=dismiss]"), v => v == "ok", 1).ConfigureAwait(false);
        }
        finally
        {
            await world.RemoveAsync(Key).ConfigureAwait(false);
        }
    }
}
