using System.Net;
using System.Text.Json.Nodes;

namespace Mercury.Core.Groups.Board;

public sealed partial class MemoryVikunja
{
    private partial HttpResponseMessage Write(string method, string path, System.Collections.Specialized.NameValueCollection query, JsonNode? body) =>
        new(HttpStatusCode.NotFound) { Content = new StringContent("{\"message\":\"not found\"}") };
}
