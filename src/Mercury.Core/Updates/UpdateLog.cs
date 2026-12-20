namespace Mercury.Core.Updates;

/// <summary>
/// One line per step of a Hermes update (start answer, phase and wait changes, escalate, cancel, the follow giving up, the
/// receipt's outcome), so an update that seemed to hang can be traced afterwards. Machine ids, phases, counts and
/// versions only: never a token, a path or a chat's title.
/// </summary>
public static class UpdateLog
{
    public sealed record Line(DateTimeOffset At, string Machine, string Event, string? Detail);

    /// <summary>Where lines go; null (the default, and in tests and headless runs) writes nothing.</summary>
    public static Action<Line>? Sink { get; set; }

    public static void Write(string machine, string evt, string? detail = null) => Sink?.Invoke(new Line(DateTimeOffset.Now, machine, evt, detail));

    /// <summary>Appends lines to <paramref name="path"/>; past <paramref name="maxBytes"/> the file moves to <c>.1</c> and starts again.</summary>
    public static Action<Line> FileSink(string path, long maxBytes = 500_000)
    {
        var gate = new Lock();
        return line =>
        {
            var text = $"{line.At:yyyy-MM-ddTHH:mm:ss.fffzzz} machine={Clean(line.Machine)} {Clean(line.Event)}" + (line.Detail is null ? "" : $" {Clean(line.Detail)}") + "\n";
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
