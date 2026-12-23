using System.Diagnostics;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class LocalConnectTimeoutTests
{
    private static GatewayConnector Hanging() => new(null,
        ensure: async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); throw new InvalidOperationException(); });

    [Fact]
    public async Task Given_a_local_gateway_whose_ensure_never_answers_When_connecting_Then_the_attempt_ends_in_a_named_failure()
    {
        // Given
        await using var service = new GatewayService(new GatewayTarget.Local(), Hanging()) { LocalConnectTimeout = TimeSpan.FromMilliseconds(150) };

        // When
        var clock = Stopwatch.StartNew();
        var attempt = service.ConnectAsync();
        var ended = await Task.WhenAny(attempt, Task.Delay(TimeSpan.FromSeconds(5)));

        // Then
        Assert.Same(attempt, ended);
        Assert.Equal(GatewayState.Failed, service.State);
        Assert.Contains("local gateway", service.Error);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"the attempt ends at its limit ({clock.Elapsed})");
    }

    [Fact]
    public async Task Given_a_local_connect_with_no_timeout_hit_When_the_caller_cancels_Then_it_reads_as_disconnected_not_failed()
    {
        // Given
        await using var service = new GatewayService(new GatewayTarget.Local(), Hanging()) { LocalConnectTimeout = TimeSpan.FromMinutes(5) };
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        // When
        await service.ConnectAsync(cancel.Token);

        // Then
        Assert.Equal(GatewayState.Disconnected, service.State);
    }
}

public class HermesCliTimeoutTests
{
    [Fact]
    public async Task Given_a_hermes_launcher_that_hangs_When_the_attempt_is_cancelled_Then_the_launcher_process_is_ended()
    {
        // Given
        if (OperatingSystem.IsWindows()) return;
        var dir = Path.Combine(Path.GetTempPath(), "hermes-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var pidFile = Path.Combine(dir, "pid");
            var script = Path.Combine(dir, "hermes");
            await File.WriteAllTextAsync(script, $"#!/bin/sh\necho $$ > '{pidFile}'\nexec sleep 60\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var cli = new HermesCli(script);
            using var cancel = new CancellationTokenSource();
            var run = cli.EnsureGatewayAsync(null, cancel.Token);
            for (var i = 0; i < 100 && !(File.Exists(pidFile) && new FileInfo(pidFile).Length > 0); i++) await Task.Delay(50);
            var pid = int.Parse((await File.ReadAllTextAsync(pidFile)).Trim());

            // When
            cancel.Cancel();
            await Record.ExceptionAsync(() => run);

            // Then
            Assert.True(await GoneAsync(pid), "the hung launcher is killed with the attempt");
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task<bool> GoneAsync(int pid)
    {
        for (var i = 0; i < 60; i++)
        {
            try { if (Process.GetProcessById(pid).HasExited) return true; }
            catch (ArgumentException) { return true; }
            await Task.Delay(50);
        }
        return false;
    }
}
