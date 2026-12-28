using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Mercury.Core.Groups.Board;

/// <summary>
/// An in-memory Vikunja board for tests and the self-check: the routes Mercury's Board tab calls (account, project, kanban
/// views, buckets with their paged tasks, project users, tasks, comments) with Vikunja's own refusals where Mercury relies on
/// them: a task's bucket is filled only through the view, <c>comment_count</c> only when asked with <c>expand</c>, a wrong
/// token answers 401. Nothing here reaches a real board. Plugged into an <see cref="HttpClient"/> as its handler.
/// </summary>
public sealed partial class MemoryVikunja : HttpMessageHandler
{
    public const string Host = "https://board.example";

    /// <summary>The address this board answers on (the self-check serves it on the address its group saved).</summary>
    public string Origin { get; set; } = Host;

    private readonly Dictionary<long, JsonObject> _tasks = [];
    private readonly Dictionary<long, long> _bucketOf = [];
    private readonly Dictionary<long, List<JsonObject>> _comments = [];
    private readonly List<(long Id, string Title)> _buckets = [];
    private readonly List<JsonObject> _users = [];
    private long _nextId = 100;

    /// <summary>The token the board accepts; any other answers 401.</summary>
    public string Token { get; set; } = "tok-member";

    /// <summary>The account the token belongs to.</summary>
    public JsonObject Me { get; set; } = new() { ["id"] = 1, ["username"] = "mia", ["name"] = "Mia", ["bot_owner_id"] = 0 };

    public long ProjectId { get; set; } = 7;

    public long ViewId { get; set; } = 20;

    public long DoneBucketId { get; set; }

    public long DefaultBucketId { get; set; }

    /// <summary>How the kanban view's kind is written: Vikunja's word, or its enum number.</summary>
    public JsonNode ViewKind { get; set; } = "kanban";

    /// <summary>The project has no kanban view (only a list).</summary>
    public bool NoKanban { get; set; }

    /// <summary>Every call fails as an unreachable board.</summary>
    public bool Down { get; set; }

    /// <summary>When set, every call answers this status.</summary>
    public int? Status { get; set; }

    /// <summary>When set, a call to this route (<c>METHOD /path</c>, no query) answers 403.</summary>
    public string? Forbid { get; set; }

    /// <summary>The board redirects every call to this address.</summary>
    public string? RedirectTo { get; set; }

    /// <summary>How many tasks one page of a column holds (Vikunja's per_page cap; small to test paging).</summary>
    public int PageCap { get; set; } = 100;

    /// <summary>The buckets route answers an empty list (the columns then come from the tasks route alone).</summary>
    public bool NoBucketList { get; set; }

    /// <summary>The board answers page 1 whatever page is asked (a board that ignores paging).</summary>
    public bool IgnorePage { get; set; }

    /// <summary>Every call, in order: method, path with query, the bearer it carried.</summary>
    public List<(string Method, string Path, string? Bearer, JsonNode? Body)> Calls { get; } = [];

    public IReadOnlyList<(long Id, string Title)> Buckets => _buckets;

    public long AddColumn(string title, bool done = false, bool isDefault = false)
    {
        var id = ++_nextId;
        _buckets.Add((id, title));
        if (done) DoneBucketId = id;
        if (isDefault || DefaultBucketId == 0) DefaultBucketId = id;
        return id;
    }

    public void AddUser(long id, string username, string? name = null) =>
        _users.Add(new JsonObject { ["id"] = id, ["username"] = username, ["name"] = name ?? "", ["bot_owner_id"] = username.StartsWith("bot-", StringComparison.Ordinal) ? 1 : 0 });

    public long AddCard(long column, string title, string description = "", string[]? assignees = null, bool done = false, string? doneAt = null, string updated = "2026-12-20T10:00:00Z", (string Title, string Hex)[]? labels = null)
    {
        var id = ++_nextId;
        _tasks[id] = new JsonObject
        {
            ["id"] = id, ["identifier"] = $"#{id}", ["title"] = title, ["description"] = description, ["done"] = done,
            ["done_at"] = doneAt ?? "0001-01-01T00:00:00Z", ["updated"] = updated, ["project_id"] = ProjectId,
            ["assignees"] = new JsonArray([.. (assignees ?? []).Select(u => (JsonNode?)UserNamed(u).DeepClone())]),
            ["labels"] = labels is null ? null : new JsonArray([.. labels.Select(l => (JsonNode?)new JsonObject { ["id"] = ++_nextId, ["title"] = l.Title, ["hex_color"] = l.Hex })]),
        };
        _bucketOf[id] = column;
        return id;
    }

    public void AddComment(long task, string author, string html, string created = "2026-12-21T09:53:00Z")
    {
        if (!_comments.TryGetValue(task, out var list)) _comments[task] = list = [];
        list.Add(new JsonObject { ["id"] = ++_nextId, ["comment"] = html, ["author"] = UserNamed(author).DeepClone(), ["created"] = created, ["updated"] = created });
    }

    public JsonObject Task(long id) => _tasks[id];

    public IReadOnlyList<long> TaskIds => [.. _tasks.Keys];

    public long ColumnOf(long task) => _bucketOf[task];

    public IReadOnlyList<JsonObject> CommentsOf(long task) => _comments.TryGetValue(task, out var list) ? list : [];

    private JsonObject UserNamed(string username) =>
        _users.FirstOrDefault(u => u["username"]?.ToString() == username) ?? (username == Me["username"]?.ToString() ? Me : new JsonObject { ["id"] = 900 + username.Length, ["username"] = username, ["name"] = "", ["bot_owner_id"] = 0 });

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var uri = request.RequestUri!;
        var bearer = request.Headers.Authorization is { Scheme: "Bearer" } auth ? auth.Parameter : null;
        var body = request.Content is null ? null : JsonNode.Parse(request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult());
        Calls.Add((request.Method.Method, uri.PathAndQuery, bearer, body));
        if (Down || $"{uri.Scheme}://{uri.Authority}" != Origin) return System.Threading.Tasks.Task.FromException<HttpResponseMessage>(new HttpRequestException("the board is down"));
        if (RedirectTo is { } to)
        {
            var moved = new HttpResponseMessage(HttpStatusCode.Redirect);
            moved.Headers.Location = new Uri(to);
            return System.Threading.Tasks.Task.FromResult(moved);
        }
        if (Status is { } forced) return System.Threading.Tasks.Task.FromResult(new HttpResponseMessage((HttpStatusCode)forced));
        if (bearer != Token) return System.Threading.Tasks.Task.FromResult(Answer(401, new JsonObject { ["message"] = "missing, malformed, expired or otherwise invalid token provided" }));
        var path = uri.AbsolutePath;
        if (!path.StartsWith("/api/v1", StringComparison.Ordinal)) return System.Threading.Tasks.Task.FromResult(Answer(404, new JsonObject { ["message"] = "not found" }));
        path = path["/api/v1".Length..];
        if (Forbid == $"{request.Method.Method} {path}") return System.Threading.Tasks.Task.FromResult(Answer(403, new JsonObject { ["message"] = "Forbidden" }));
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        try { return System.Threading.Tasks.Task.FromResult(Route(request.Method.Method, path, query, body)); }
        catch (KeyNotFoundException) { return System.Threading.Tasks.Task.FromResult(Answer(404, new JsonObject { ["message"] = "not found" })); }
    }

    private static HttpResponseMessage Answer(int code, JsonNode body, int pages = 1)
    {
        var response = new HttpResponseMessage((HttpStatusCode)code) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        response.Headers.Add("X-Pagination-Total-Pages", pages.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return response;
    }

    private HttpResponseMessage Route(string method, string path, System.Collections.Specialized.NameValueCollection query, JsonNode? body)
    {
        var p = $"/projects/{ProjectId}";
        switch (method, path)
        {
            case ("GET", "/user"):
                return Answer(200, Me.DeepClone());
            case ("GET", "/token/test"):
                return Answer(200, new JsonObject { ["message"] = "ok" });
            case ("GET", var project) when project == p:
                return Answer(200, new JsonObject { ["id"] = ProjectId, ["title"] = "Board" });
            case ("GET", var views) when views == p + "/views":
                return Answer(200, new JsonArray([.. Views()]));
            case ("GET", var buckets) when buckets == $"{p}/views/{ViewId}/buckets":
                return Answer(200, new JsonArray([.. _buckets.Where(_ => !NoBucketList).Select(b => (JsonNode?)new JsonObject { ["id"] = b.Id, ["title"] = b.Title })]));
            case ("GET", var tasks) when tasks == $"{p}/views/{ViewId}/tasks":
                return ViewTasks(query);
            case ("GET", var users) when users == p + "/users":
                return Answer(200, new JsonArray([.. _users.Select(u => u.DeepClone())]));
        }
        return Write(method, path, query, body);
    }

    private IEnumerable<JsonNode?> Views()
    {
        yield return new JsonObject { ["id"] = ViewId - 1, ["view_kind"] = "list", ["done_bucket_id"] = 0, ["default_bucket_id"] = 0 };
        if (NoKanban) yield break;
        yield return new JsonObject { ["id"] = ViewId, ["view_kind"] = ViewKind.DeepClone(), ["done_bucket_id"] = DoneBucketId, ["default_bucket_id"] = DefaultBucketId };
    }

    // Each bucket pages on its own; a task's bucket_id and (only when asked) comment_count are filled in this route alone.
    private HttpResponseMessage ViewTasks(System.Collections.Specialized.NameValueCollection query)
    {
        var page = !IgnorePage && int.TryParse(query["page"], out var pg) ? Math.Max(1, pg) : 1;
        var per = Math.Min(PageCap, int.TryParse(query["per_page"], out var pp) ? pp : 50);
        var counted = (query["expand"] ?? "").Split(',').Contains("comment_count");
        var pages = 1;
        var result = new JsonArray();
        foreach (var (id, title) in _buckets)
        {
            var all = _tasks.Values.Where(t => _bucketOf[t["id"]!.GetValue<long>()] == id).OrderBy(t => t["id"]!.GetValue<long>()).ToList();
            pages = Math.Max(pages, (all.Count + per - 1) / per);
            var slice = all.Skip((page - 1) * per).Take(per).Select(t =>
            {
                var copy = (JsonObject)t.DeepClone();
                copy["bucket_id"] = id;
                if (counted) copy["comment_count"] = CommentsOf(t["id"]!.GetValue<long>()).Count;
                return (JsonNode?)copy;
            });
            result.Add(new JsonObject { ["id"] = id, ["title"] = title, ["count"] = all.Count, ["tasks"] = new JsonArray([.. slice]) });
        }
        return Answer(200, result, pages);
    }

    private partial HttpResponseMessage Write(string method, string path, System.Collections.Specialized.NameValueCollection query, JsonNode? body);
}
