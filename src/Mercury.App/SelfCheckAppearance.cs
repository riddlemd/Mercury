using System.Text.Json.Nodes;
using Mercury.Core.Gateway;

namespace Mercury.App;

/// <summary>
/// A self-check's agent appearance writes land here, never on a real agent: <c>profiles.configure</c> carrying <c>ui_meta</c> is
/// kept in memory (with its revision), and the roster reads (<c>profiles.list</c> and <c>GET /api/profiles</c>) show the kept
/// appearance over the real one. Every other call passes through, so the rest of the check still reads the real gateway.
/// </summary>
internal sealed class SelfCheckAppearance
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (JsonObject Meta, long Revision)> _written = new(StringComparer.Ordinal);

    /// <summary>The one overlay every connection of this run is wrapped with.</summary>
    internal static SelfCheckAppearance? Current { get; private set; }

    internal static (IGatewayRpc, IRestClient) Wrap(IGatewayRpc rpc, IRestClient http)
    {
        var overlay = Current ??= new SelfCheckAppearance();
        return (new Rpc(rpc, overlay), new Rest(http, overlay));
    }

    /// <summary>Forgets every kept appearance, so the agents read as the real gateway has them.</summary>
    internal void Clear()
    {
        lock (_gate) _written.Clear();
    }

    /// <summary>How many appearances were kept (a check that the writes did not pass through to the real gateway).</summary>
    internal int Kept
    {
        get { lock (_gate) return _written.Count; }
    }

    private JsonObject Configure(JsonObject? parameters)
    {
        var name = parameters?["name"]?.GetValue<string>() ?? "";
        var meta = (parameters?["ui_meta"]?["hermes-bots"] as JsonObject)?.DeepClone() as JsonObject ?? [];
        var expected = parameters?["ui_meta_expected_revisions"]?["hermes-bots"]?.GetValue<long>() ?? 0;
        lock (_gate)
        {
            // The first write of an agent is against the real gateway's revision, which the overlay then counts on from.
            if (_written.TryGetValue(name, out var now) && expected != now.Revision)
                return new JsonObject { ["applied"] = new JsonObject { ["ui_meta_conflicts"] = new JsonArray("hermes-bots") } };
            _written[name] = (meta, expected + 1);
        }
        return new JsonObject { ["applied"] = new JsonObject() };
    }

    private void Overlay(JsonNode? body)
    {
        foreach (var row in body?["profiles"] as JsonArray ?? [])
        {
            if (row is not JsonObject p || p["name"]?.GetValue<string>() is not { } name) continue;
            (JsonObject Meta, long Revision) kept;
            lock (_gate)
            {
                if (!_written.TryGetValue(name, out kept)) continue;
            }
            var real = p["ui_meta"]?["hermes-bots"] as JsonObject;
            var meta = (JsonObject)kept.Meta.DeepClone();
            // Chat, image and pet ride their own assets and are never written through the metadata.
            foreach (var key in new[] { "chat", "image", "pet" })
                if (real?[key] is { } asset) meta[key] = asset.DeepClone();
            var uiMeta = p["ui_meta"] as JsonObject ?? [];
            uiMeta["hermes-bots"] = meta;
            p["ui_meta"] = uiMeta;
            var revisions = p["ui_meta_revisions"] as JsonObject ?? [];
            revisions["hermes-bots"] = kept.Revision;
            p["ui_meta_revisions"] = revisions;
        }
    }

    private sealed class Rpc(IGatewayRpc inner, SelfCheckAppearance overlay) : IGatewayRpc
    {
        public async Task<JsonNode?> RequestAsync(string method, JsonObject? parameters = null, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            if (method == "profiles.configure" && parameters?["ui_meta"] is not null) return overlay.Configure(parameters);
            var result = await inner.RequestAsync(method, parameters, timeout, ct).ConfigureAwait(false);
            if (method == "profiles.list") overlay.Overlay(result);
            return result;
        }

        public Task AnswerServerRequestAsync(JsonNode id, JsonObject result) => inner.AnswerServerRequestAsync(id, result);

        public Task DeclineServerRequestAsync(JsonNode id, int code, string message) => inner.DeclineServerRequestAsync(id, code, message);
    }

    private sealed class Rest(IRestClient inner, SelfCheckAppearance overlay) : IRestClient
    {
        public async Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default)
        {
            var response = await inner.GetAsync(path, profileHome, etag, ct).ConfigureAwait(false);
            if (path == "/api/profiles") overlay.Overlay(response.Body);
            return response;
        }

        public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default) =>
            inner.SendAsync(method, path, body, profileHome, ct);

        public void Dispose() => inner.Dispose();
    }
}
