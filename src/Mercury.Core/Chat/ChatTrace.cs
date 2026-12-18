namespace Mercury.Core.Chat;

/// <summary>
/// A one-line-per-step record of how each tab's chat got its session and where its prompts went (create, open,
/// bind, submit, refuse), so a prompt that reached the wrong session can be traced afterwards. Ids and the
/// session's source only: never prompt text, tokens or paths.
/// </summary>
public static class ChatTrace
{
    public sealed record Line(DateTimeOffset At, string Kind, string? Tab, string? Profile, string? Stored, string? Runtime, string? Source);

    /// <summary>Where lines go; null (the default, and in tests and headless runs) writes nothing.</summary>
    public static Action<Line>? Sink { get; set; }

    public static void Write(string kind, string? tab, string? profile, string? stored, string? runtime, string? source) =>
        Sink?.Invoke(new Line(DateTimeOffset.Now, kind, tab, profile, stored, runtime, source));

    /// <summary>Appends lines to <paramref name="path"/>; past <paramref name="maxBytes"/> the file moves to
    /// <c>.1</c> (replacing the older one) and starts again, so it never grows without bound.</summary>
    public static Action<Line> FileSink(string path, long maxBytes = 1_000_000)
    {
        var gate = new Lock();
        return line =>
        {
            var text = $"{line.At:yyyy-MM-ddTHH:mm:ss.fffzzz} {line.Kind} tab={Clean(line.Tab)} profile={Clean(line.Profile)} "
                + $"stored={Clean(line.Stored)} runtime={Clean(line.Runtime)} source={Clean(line.Source)}\n";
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

    // One field never spans lines or spaces into the next one.
    private static string Clean(string? value) => string.IsNullOrEmpty(value) ? "-" : value.Replace('\n', ' ').Replace('\r', ' ');
}
