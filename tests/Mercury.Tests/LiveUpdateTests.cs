using Mercury.Core.Gateway;
using Mercury.Core.Updates;
using Xunit.Abstractions;

namespace Mercury.Tests;

/// <summary>GET-only proof against this machine's real gateway (MERCURY_LIVE_GATEWAY=1). It never calls the update, cancel
/// or channel routes.</summary>
public class LiveUpdateTests(ITestOutputHelper output)
{
    [LiveFact]
    public async Task Given_the_local_gateway_When_its_update_routes_are_read_Then_the_check_work_status_and_receipt_parse()
    {
        // Given
        await using var channel = await new GatewayConnector().ConnectAsync(new GatewayTarget.Local());
        using var http = new NativeHttpClient(channel.LocalEndpoint!);
        var client = new HermesUpdateClient(http);

        // When
        var check = await client.CheckAsync();
        var status = MachineVersionStatus.From(check);
        var work = await client.ActiveWorkAsync();
        var last = await client.StatusAsync(null);
        var receipt = await client.ReceiptAsync();
        var version = await client.StatusVersionAsync();

        // Then
        output.WriteLine($"check: install_method={check.InstallMethod} current_version={check.Current} behind={check.Behind} check_ran={check.CheckRan} update_available={check.UpdateAvailable} can_apply={check.CanApply} channel={check.Channel} source_version={check.SourceVersion} channel_selectable={check.ChannelSelectable} command={check.UpdateCommand} message={check.Message}");
        output.WriteLine($"parsed: state={status.State} current={status.Current} latest={status.Latest} channel={status.Channel} reason={status.Reason} tooltip={status.Tooltip("This device")}");
        output.WriteLine($"active-work: count={work.Count} kinds={string.Join(",", work.Units.Select(u => u.Kind))}");
        output.WriteLine($"action status: running={last.Running} exit={last.ExitCode} lines={last.Lines.Count}");
        output.WriteLine($"receipt: {(receipt is null ? "none" : $"outcome={receipt.Outcome} post_version={receipt.PostVersion} finished={receipt.Finished}")}");
        output.WriteLine($"/api/status version: {version}");
        Assert.NotNull(check.Current);
        Assert.NotEqual(VersionState.Idle, status.State);
        Assert.True(work.Count >= 0);
    }
}
