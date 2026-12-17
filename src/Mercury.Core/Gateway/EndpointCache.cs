using System.Text.Json;

namespace Mercury.Core.Gateway;

/// <summary>
/// The last endpoint <c>gateway ensure</c> answered, per profile. Ensure costs a Python start (seconds);
/// a cached owner proves itself by minting a ticket and accepting the socket, so a stale entry costs
/// one failed dial before the re-ensure. It holds no credential.
/// </summary>
public sealed class EndpointCache(string path)
{
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppInfo.Name, "gateway-endpoints.json");

    public GatewayEndpoint? Load(string? profile)
    {
        try { return ReadAll().GetValueOrDefault(Key(profile)); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    public void Save(string? profile, GatewayEndpoint endpoint) => Update(all => all[Key(profile)] = endpoint);

    public void Forget(string? profile) => Update(all => all.Remove(Key(profile)));

    private void Update(Action<Dictionary<string, GatewayEndpoint>> change)
    {
        try
        {
            Dictionary<string, GatewayEndpoint> all;
            try { all = ReadAll(); } catch (JsonException) { all = []; }
            change(all);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(all));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // A cache that can't be written only costs speed.
    }

    private Dictionary<string, GatewayEndpoint> ReadAll() =>
        File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, GatewayEndpoint>>(File.ReadAllText(path)) ?? [] : [];

    private static string Key(string? profile) => profile ?? "";
}
