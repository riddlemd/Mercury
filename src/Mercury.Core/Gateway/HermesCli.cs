using System.Diagnostics;
using System.Text.Json;

namespace Mercury.Core.Gateway;

/// <summary>Runs the <c>hermes</c> launcher. A GUI app's PATH rarely holds it, so known install spots come first.</summary>
public sealed class HermesCli(string? executable = null, string? hermesHome = null)
{
    public string Executable { get; } = executable ?? Locate()
        ?? throw new GatewayConnectException("Hermes is not installed: no 'hermes' launcher found");

    public static string? Locate()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var hermesHome = HermesHome.Default;
        var exe = OperatingSystem.IsWindows() ? "hermes.exe" : "hermes";
        IEnumerable<string> candidates =
        [
            Environment.GetEnvironmentVariable("MERCURY_HERMES") ?? "",
            Path.Combine(hermesHome, "hermes-agent", ".hermes", "bin", exe),
            // The Windows installer's shim folder, which it adds to the user's PATH.
            Path.Combine(hermesHome, "bin", exe),
            Path.Combine(home, ".local", "bin", exe),
            .. (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Where(d => d.Length > 0).Select(d => Path.Combine(d, exe)),
        ];
        return candidates.FirstOrDefault(c => c.Length > 0 && File.Exists(c));
    }

    /// <summary><c>hermes [--profile p] gateway ensure --json</c>: starts the owner if none runs.</summary>
    public async Task<GatewayEnsureResult> EnsureGatewayAsync(string? profile, CancellationToken ct = default)
    {
        string[] args = [.. profile is null ? [] : new[] { "--profile", profile }, "gateway", "ensure", "--json"];
        var (code, stdout, stderr) = await RunAsync(args, ct).ConfigureAwait(false);
        GatewayEnsureResult? result = null;
        try { result = JsonSerializer.Deserialize<GatewayEnsureResult>(LastJsonLine(stdout)); }
        catch (JsonException) { }
        if (result is null)
            throw new GatewayConnectException($"gateway ensure gave no answer (exit {code}): {FirstLine(stderr)}");
        if (code != 0 || !result.Attachable)
            throw new GatewayConnectException(
                $"Gateway {result.State ?? "inaccessible"} ({result.ReasonCode ?? "ensure_failed"})"
                + (string.IsNullOrWhiteSpace(result.Detail) ? "" : $": {FirstLine(result.Detail)}"));
        return result;
    }

    private async Task<(int Code, string Stdout, string Stderr)> RunAsync(string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(Executable) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // An inherited HERMES_HOME (Mercury launched from a profile's shell) would pick that profile's home.
        if (hermesHome is null) psi.Environment.Remove("HERMES_HOME");
        else psi.Environment["HERMES_HOME"] = hermesHome;
        using var process = Process.Start(psi) ?? throw new GatewayConnectException("Could not start hermes");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        try { await process.WaitForExitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            // A launcher left running after its attempt is given up would pile up with every retry.
            try { process.Kill(true); } catch (InvalidOperationException) { }
            throw;
        }
        return (process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
    }

    internal static string LastJsonLine(string text) =>
        text.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith('{')) ?? text.Trim();

    private static string FirstLine(string text) => text.Trim().Split('\n')[0];
}
