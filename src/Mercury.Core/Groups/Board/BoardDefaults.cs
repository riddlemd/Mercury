using System.Globalization;

namespace Mercury.Core.Groups.Board;

/// <summary>Where the token a board session uses came from.</summary>
public enum BoardTokenSource { None, Group, Default }

/// <summary>The token to use for a group's board (null when there is none) and where it came from.</summary>
public sealed record BoardTokenChoice(string? Token, BoardTokenSource Source);

/// <summary>The form fields of a new board, as text.</summary>
public sealed record BoardFormFields(string Url, string Project, string Every);

/// <summary>
/// The person's default Vikunja settings (Settings › Boards): the board address and check interval new group boards start
/// with (kept in <see cref="CollabDefaults"/>), and their own token (kept in <see cref="BoardTokenStore"/> under <see cref="TokenKey"/>).
/// The default token is only ever used for a board at the default address: it never goes to another server.
/// </summary>
public static class BoardDefaults
{
    /// <summary>The token store's reserved key for the default token. No group key can be this (the store refuses it).</summary>
    public const string TokenKey = "*default*";

    /// <summary>Whether two board addresses are the same server: same scheme, host (any case), port and path.</summary>
    public static bool SameAddress(string? a, string? b)
    {
        if (!Uri.TryCreate(BoardConfig.CleanUrl(a), UriKind.Absolute, out var x) || !Uri.TryCreate(BoardConfig.CleanUrl(b), UriKind.Absolute, out var y)) return false;
        return x.Scheme == y.Scheme && x.Host == y.Host && x.Port == y.Port
            && string.Equals(x.AbsolutePath.TrimEnd('/'), y.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal);
    }

    /// <summary>The token for a group's board: its own, else the default one when the board is at the default address.</summary>
    public static BoardTokenChoice Resolve(BoardConfig? board, string? groupToken, string? defaultToken, string? defaultAddress)
    {
        if (groupToken?.Trim() is { Length: > 0 } own) return new(own, BoardTokenSource.Group);
        if (board is { IsSet: true } && defaultToken?.Trim() is { Length: > 0 } fallback && SameAddress(board.Url, defaultAddress))
            return new(fallback, BoardTokenSource.Default);
        return new(null, BoardTokenSource.None);
    }

    /// <summary>The board form when Vikunja is first picked: an empty form (no address, no project) takes the default address and
    /// interval; a form with anything in it is left as typed. The project is always the group's own choice.</summary>
    public static BoardFormFields Prefill(string? url, string? project, string? every, CollabDefaults defaults)
    {
        if ((url ?? "").Trim().Length > 0 || (project ?? "").Trim().Length > 0) return new(url ?? "", project ?? "", every ?? "");
        return new(BoardConfig.CleanUrl(defaults.BoardUrl), "", EveryText(defaults));
    }

    /// <summary>The default interval as text, the built-in one when the saved number is out of range.</summary>
    public static string EveryText(CollabDefaults defaults) =>
        (BoardConfig.ParseEvery(defaults.BoardEvery.ToString(CultureInfo.InvariantCulture)) ?? BoardConfig.DefaultEvery).ToString(CultureInfo.InvariantCulture);

    /// <summary>What's wrong with the defaults as typed: the same rules as a group's board, except that no address at all is fine.</summary>
    public static BoardFieldErrors Check(string? url, string? every)
    {
        var errors = BoardConfig.Check(BoardKind.Vikunja, url, null, every);
        return (url ?? "").Trim().Length == 0 ? errors with { Url = null } : errors;
    }
}
