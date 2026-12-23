namespace Mercury.Core.Groups.Board;

/// <summary>Whether a pasted personal token can be kept, and what to tell the person.</summary>
public sealed record BoardVerdict(bool Accept, string Message, string? Username = null);

/// <summary>
/// Checks the person's own board token before it is kept, by asking the board (<see cref="IBoardProbe"/>): whose account it is,
/// that it is not a bot (edits made with it must not pose as one) and that the account can see the group's project.
/// </summary>
public static class BoardTokenCheck
{
    public static async Task<BoardVerdict> RunAsync(IBoardProbe probe, string url, string? project, string token, CancellationToken ct = default)
    {
        if (token.Trim().Length == 0) return new(false, "Paste your Vikunja token first.");
        var who = await probe.WhoAsync(url, token.Trim(), ct).ConfigureAwait(false);
        switch (who.Status)
        {
            case BoardProbeStatus.Rejected: return new(false, "The board refused this token. Check that you copied all of it.");
            case BoardProbeStatus.Unreachable: return new(false, $"Couldn't check the token: {who.Error ?? "the board didn't answer"}.");
            case BoardProbeStatus.Unreadable: return new(false, "The token works but can't read its own account. Give it the “user” read permission in Vikunja so Mercury can tell whose it is.");
        }
        if (who.IsBot) return new(false, $"{who.Username} is a bot account: edits made with it would look like the bot's. Use a token from your own account (Vikunja › Settings › API tokens).", who.Username);
        var note = "";
        if (project?.Trim() is { Length: > 0 } p)
        {
            switch (await probe.ProjectAsync(url, token.Trim(), p, ct).ConfigureAwait(false))
            {
                case ProjectAccess.Hidden: return new(false, $"{who.Username} can't see project {p} on the board. Share the project with that account, or check the project id.", who.Username);
                case ProjectAccess.Unknown: note = $" Mercury couldn't confirm that the account can see project {p}.";
                    break;
            }
        }
        return new(true, $"Signed in as {who.Username}.{note}", who.Username);
    }
}
