using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Mercury.Core.Groups.Board;

public sealed partial class MemoryVikunja
{
    /// <summary>Every write answers 403, as for a token that may only read.</summary>
    public bool ReadOnly { get; set; }

    private static HttpResponseMessage Json(int code, JsonNode body) => Answer(code, body);

    // The write routes, with Vikunja's own behaviour where Mercury relies on it: moving a task into the view's done bucket marks it
    // done and moving it out reopens it; a task update REPLACES the task (fields left out are reset), so a client must send it whole.
    private partial HttpResponseMessage Write(string method, string path, System.Collections.Specialized.NameValueCollection query, JsonNode? body)
    {
        if (ReadOnly && method != "GET") return Json(403, new JsonObject { ["message"] = "Forbidden" });
        var p = $"/projects/{ProjectId}";
        if (method == "POST" && path.StartsWith($"{p}/views/{ViewId}/buckets/", StringComparison.Ordinal) && path.EndsWith("/tasks", StringComparison.Ordinal))
        {
            var bucket = long.Parse(path[$"{p}/views/{ViewId}/buckets/".Length..^"/tasks".Length], System.Globalization.CultureInfo.InvariantCulture);
            var task = body?["task_id"]?.GetValue<long>() ?? 0;
            if (_buckets.All(b => b.Id != bucket) || !_tasks.ContainsKey(task) || body?["bucket_id"]?.GetValue<long>() != bucket || body?["project_view_id"]?.GetValue<long>() != ViewId)
                return Json(400, new JsonObject { ["message"] = "invalid task bucket" });
            Place(task, bucket);
            return Json(200, new JsonObject { ["task_id"] = task, ["bucket_id"] = bucket });
        }
        if (method == "PUT" && path == p + "/tasks")
        {
            var title = body?["title"]?.ToString() ?? "";
            if (title.Trim().Length == 0) return Json(400, new JsonObject { ["message"] = "task title can't be empty" });
            var id = AddCard(DefaultBucketId, title);
            _tasks[id]["description"] = body?["description"]?.ToString() ?? "";
            return Json(201, _tasks[id].DeepClone());
        }
        if (path.StartsWith("/tasks/", StringComparison.Ordinal))
        {
            var rest = path["/tasks/".Length..].Split('/');
            var id = long.Parse(rest[0], System.Globalization.CultureInfo.InvariantCulture);
            if (!_tasks.TryGetValue(id, out var task)) return Json(404, new JsonObject { ["message"] = "not found" });
            switch (method, string.Join('/', rest[1..]))
            {
                case ("GET", ""):
                    return Json(200, task.DeepClone());
                case ("POST", ""):
                    Replace(id, body as JsonObject ?? new JsonObject());
                    return Json(200, _tasks[id].DeepClone());
                case ("GET", "comments"):
                    return Json(200, new JsonArray([.. CommentsOf(id).Select(c => c.DeepClone())]));
                case ("PUT", "comments"):
                    if (body?["comment"]?.ToString() is not { Length: > 0 } html) return Json(400, new JsonObject { ["message"] = "comment can't be empty" });
                    AddComment(id, Me["username"]!.ToString(), html, "2026-12-23T10:00:00Z");
                    return Json(201, _comments[id][^1].DeepClone());
                case ("POST", "assignees/bulk"):
                    var users = (body?["assignees"] as JsonArray ?? []).OfType<JsonObject>()
                        .Select(a => _users.Concat([Me]).FirstOrDefault(u => u["id"]?.GetValue<long>() == a["id"]?.GetValue<long>())).ToList();
                    if (users.Any(u => u is null)) return Json(400, new JsonObject { ["message"] = "user does not exist" });
                    task["assignees"] = new JsonArray([.. users.Select(u => (JsonNode?)u!.DeepClone())]);
                    return Json(201, new JsonObject { ["message"] = "The task was successfully updated." });
            }
        }
        return Json(404, new JsonObject { ["message"] = "not found" });
    }

    private void Place(long task, long bucket)
    {
        _bucketOf[task] = bucket;
        if (bucket == DoneBucketId && DoneBucketId != 0) (_tasks[task]["done"], _tasks[task]["done_at"]) = (true, "2026-12-23T10:00:00Z");
        else if (_tasks[task]["done"]?.GetValue<bool>() == true) (_tasks[task]["done"], _tasks[task]["done_at"]) = (false, "0001-01-01T00:00:00Z");
    }

    private void Replace(long id, JsonObject body)
    {
        var old = _tasks[id];
        var next = new JsonObject
        {
            ["id"] = id, ["identifier"] = old["identifier"]?.DeepClone(), ["project_id"] = old["project_id"]?.DeepClone(), ["updated"] = "2026-12-23T10:00:00Z",
            ["assignees"] = old["assignees"]?.DeepClone(),
            ["title"] = body["title"]?.ToString() ?? "", ["description"] = body["description"]?.ToString() ?? "",
            ["done"] = body["done"]?.GetValue<bool>() ?? false, ["done_at"] = body["done_at"]?.ToString() ?? "0001-01-01T00:00:00Z",
            ["priority"] = body["priority"]?.GetValue<int>() ?? 0, ["due_date"] = body["due_date"]?.ToString() ?? "0001-01-01T00:00:00Z",
        };
        var wasDone = old["done"]?.GetValue<bool>() == true;
        _tasks[id] = next;
        // Done flips move the task to the done bucket (or back to the default one), as Vikunja does for a view with a done bucket.
        if (next["done"]!.GetValue<bool>() && !wasDone && DoneBucketId != 0) _bucketOf[id] = DoneBucketId;
        else if (!next["done"]!.GetValue<bool>() && wasDone && _bucketOf[id] == DoneBucketId) _bucketOf[id] = DefaultBucketId;
    }
}
