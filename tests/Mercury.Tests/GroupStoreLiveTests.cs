using Mercury.Core.Gateway;
using Mercury.Core.Groups.Store;

namespace Mercury.Tests;

/// <summary>The group store's routes against this device's real gateway, READ ONLY (home, list, stat): nothing is written.</summary>
public class GroupStoreLiveTests
{
    [LiveFact]
    public async Task Given_the_local_gateway_When_the_store_reads_through_the_ticket_client_Then_home_list_and_stat_answer()
    {
        // Given
        await using var channel = await new GatewayConnector().ConnectAsync(new GatewayTarget.Local());
        using var rest = new NativeHttpClient(channel.LocalEndpoint!);
        var files = new RestMachineFiles(rest);

        // When
        var home = await files.HomeAsync();
        var listing = await files.ListAsync(home);
        var store = await files.ListAsync(StorePaths.Groups(home));
        var file = listing!.FirstOrDefault(e => !e.IsDirectory && e.Name.EndsWith(".md", StringComparison.OrdinalIgnoreCase));
        var stat = file is null ? null : await files.StatAsync(file.Path);
        var missing = await files.StatAsync(StorePaths.GroupFile(home, "no-such-group-000000"));

        // Then
        Assert.False(string.IsNullOrEmpty(home));
        Assert.NotEmpty(listing!);
        if (file is not null) Assert.False(string.IsNullOrEmpty(stat!.Stamp));
        Assert.Null(missing);
        Console.WriteLine($"local store: {(store is null ? "none" : $"{store.Count} groups")}; stat {(file is null ? "skipped" : "ok")}");
    }
}
