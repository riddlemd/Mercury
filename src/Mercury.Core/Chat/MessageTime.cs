using System.Globalization;

namespace Mercury.Core.Chat;

/// <summary>
/// A message's time as the reference client's hover time writes it (<c>thread/timestamp.ts</c>,
/// <c>message-hover-time.tsx</c>): the clock today, "Yesterday, …", else the date; days counted by local midnight.
/// </summary>
public static class MessageTime
{
    private static readonly CultureInfo s_en = CultureInfo.GetCultureInfo("en-US");

    public static string Label(DateTimeOffset at, DateTimeOffset now)
    {
        var local = at.ToLocalTime();
        var days = (now.ToLocalTime().Date - local.Date).Days;
        var clock = local.ToString("h:mm tt", s_en);
        return days switch
        {
            0 => clock,
            1 => $"Yesterday, {clock}",
            _ => $"{local.ToString("MMM d", s_en)}, {clock}",
        };
    }

    /// <summary>The hover text: "5 minutes ago · Thursday, December 17, 2026 at 3:27 PM" within a day, else the date alone.</summary>
    public static string Tooltip(DateTimeOffset at, DateTimeOffset now)
    {
        var local = at.ToLocalTime();
        var full = $"{local.ToString("dddd, MMMM d, yyyy", s_en)} at {local.ToString("h:mm tt", s_en)}";
        var age = now - at;
        return age < TimeSpan.FromDays(1) && age >= TimeSpan.Zero ? $"{Ago(age)} · {full}" : full;
    }

    // Intl.RelativeTimeFormat's English, numeric "always": "now"-ish ages read in seconds.
    private static string Ago(TimeSpan age) => age.TotalMinutes switch
    {
        < 1 => Plural((int)age.TotalSeconds, "second"),
        < 60 => Plural((int)age.TotalMinutes, "minute"),
        _ => Plural((int)age.TotalHours, "hour"),
    };

    private static string Plural(int n, string unit) => $"{n} {unit}{(n == 1 ? "" : "s")} ago";
}
