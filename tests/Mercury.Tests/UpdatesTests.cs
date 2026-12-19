using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using Mercury.Core.Updates;

namespace Mercury.Tests;

/// <summary>A REST client that answers each route from a script: the n-th call gets the n-th answer (a body or an exception),
/// the last answer repeating. Every call is recorded.</summary>
internal sealed class ScriptedRest : IRestClient
{
    private readonly Dictionary<string, List<object>> _script = [];
    private readonly Dictionary<string, int> _used = [];
    public readonly List<(string Method, string Path, string? Body)> Calls = [];

    public ScriptedRest On(string method, string route, params object[] answers)
    {
        _script[$"{method} {route}"] = [.. answers.Select(a => a is string s ? JsonNode.Parse(s)! : a)];
        return this;
    }

    public IEnumerable<string> Routes => Calls.Select(c => $"{c.Method} {c.Path.Split('?')[0]}");

    public int Count(string method, string route) => Routes.Count(r => r == $"{method} {route}");

    private object Next(string method, string path)
    {
        var key = $"{method} {path.Split('?')[0]}";
        if (!_script.TryGetValue(key, out var list)) throw new GatewayRpcException(key, 404, "Not Found");
        var i = _used.GetValueOrDefault(key);
        _used[key] = i + 1;
        return list[Math.Min(i, list.Count - 1)];
    }

    private static JsonNode? Resolve(object answer) => answer is Exception e ? throw e : (JsonNode?)answer;

    public Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default)
    {
        Calls.Add(("GET", path, null));
        return Task.FromResult(new RestResponse(Resolve(Next("GET", path)), null, false));
    }

    public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default)
    {
        Calls.Add((method.Method, path, body?.ToJsonString()));
        return Task.FromResult(Resolve(Next(method.Method, path)));
    }

    public void Dispose() { }
}

public class UpdateParseTests
{
    private const string Behind = """{"install_method":"git","current_version":"1.0.3+12.g1a2b3c4","behind":4,"update_available":true,"can_apply":true,"channel":"stable","branch":"main","source_version":"1.0.4","channel_selectable":true,"update_command":"hermes update","message":null}""";

    private static MachineVersionStatus Status(string json) => MachineVersionStatus.From(UpdateParse.Check(JsonNode.Parse(json)));

    [Fact]
    public void Given_a_check_that_is_behind_When_read_Then_an_update_is_available_naming_both_ends_without_the_commit()
    {
        // Given / When
        var status = Status(Behind);

        // Then
        Assert.Equal(VersionState.Available, status.State);
        Assert.Equal("1.0.3+12", status.Current);
        Assert.Equal("1.0.4", status.Latest);
        Assert.Equal(4, status.Behind);
        Assert.Equal("stable", status.Channel);
        Assert.True(status.ChannelSelectable);
        Assert.True(status.CanUpdate);
    }

    [Fact]
    public void Given_a_check_that_is_not_behind_When_read_Then_it_is_up_to_date_and_offers_no_update()
    {
        var status = Status("""{"current_version":"1.0.4","behind":0,"update_available":false,"can_apply":true}""");

        Assert.Equal(VersionState.UpToDate, status.State);
        Assert.False(status.CanUpdate);
    }

    [Fact]
    public void Given_a_check_whose_update_source_did_not_answer_When_read_Then_it_failed_and_says_why_instead_of_up_to_date()
    {
        var status = Status("""{"current_version":"1.0.4","behind":null,"update_available":false,"can_apply":true,"message":"Couldn't reach the update source — try again later."}""");

        Assert.Equal(VersionState.Failed, status.State);
        Assert.Equal("couldn’t reach the update source", status.Reason);
        Assert.Equal("1.0.4", status.Current);
    }

    [Fact]
    public void Given_a_check_with_an_unknown_commit_count_When_read_Then_an_update_is_still_available_without_a_count()
    {
        var status = Status("""{"current_version":"1.0.4","behind":-1,"update_available":true,"can_apply":true}""");

        Assert.Equal(VersionState.Available, status.State);
        Assert.Null(status.Behind);
    }

    [Fact]
    public void Given_an_older_gateway_with_no_behind_field_When_read_Then_it_is_not_behind()
    {
        var status = Status("""{"current_version":"1.0.4","update_available":false,"can_apply":true}""");

        Assert.Equal(VersionState.UpToDate, status.State);
        Assert.Equal(0, status.Behind);
    }

    [Fact]
    public void Given_a_machine_that_cannot_apply_updates_When_read_Then_it_is_manual_with_its_message_and_command_and_offers_no_update()
    {
        var status = Status("""{"install_method":"docker","current_version":"1.0.4","behind":null,"update_available":false,"can_apply":false,"update_command":"docker pull hermes","message":"Hermes runs in a container."}""");

        Assert.Equal(VersionState.Manual, status.State);
        Assert.Equal("Hermes runs in a container.", status.Note);
        Assert.Equal("docker pull hermes", status.Command);
        Assert.False(status.CanUpdate);
    }

    [Theory]
    [InlineData("""{"current_version":"1.0.5","behind":2,"update_available":true,"can_apply":true,"rollback_to":"1.0.4","message":"This build is newer."}""")]
    [InlineData("""{"current_version":"1.0.5","behind":0,"update_available":false,"can_apply":true,"held":"downgrade","message":"Held."}""")]
    public void Given_a_build_newer_than_the_release_When_read_Then_it_is_not_behind_but_keeps_the_gateways_note(string json)
    {
        var status = Status(json);

        Assert.Equal(VersionState.UpToDate, status.State);
        Assert.NotNull(status.Note);
    }

    [Fact]
    public void Given_a_version_below_what_mercury_needs_When_read_Then_it_is_too_old_for_updating_with_the_minimum_named()
    {
        var status = Status("""{"current_version":"2026.8.27","behind":10,"update_available":true,"can_apply":true,"update_command":"hermes update"}""");

        Assert.Equal(VersionState.TooOld, status.State);
        Assert.Equal("updating from Mercury", status.Feature);
        Assert.Equal("1.0.0", status.Required);
        Assert.Equal("hermes update", status.Command);
        Assert.False(status.CanUpdate);
        Assert.Equal("Hermes on Studio is too old for updating from Mercury; update to ≥ 1.0.0", status.Tooltip("Studio"));
    }

    [Fact]
    public void Given_a_gateway_whose_update_routes_answer_404_When_read_Then_it_is_too_old_and_keeps_the_version_the_status_route_gave()
    {
        var status = MachineVersionStatus.From(new GatewayRpcException("GET /api/hermes/update/check", 404, "Not Found"), "0.9.2");

        Assert.Equal(VersionState.TooOld, status.State);
        Assert.Equal("0.9.2", status.Current);
        Assert.Equal("Hermes on Box is too old for updating from Mercury; update to ≥ 1.0.0", status.Tooltip("Box"));
    }

    [Fact]
    public void Given_other_failures_When_read_Then_the_state_is_failed_with_the_reason_never_too_old()
    {
        var server = MachineVersionStatus.From(new GatewayRpcException("GET /api/hermes/update/check", 500, "internal"), null);
        var auth = MachineVersionStatus.From(new GatewayAuthException("refused"), null);
        var offline = MachineVersionStatus.From(new HttpRequestException("Connection refused\nby host"), "1.0.4");

        Assert.Equal((VersionState.Failed, "internal"), (server.State, server.Reason));
        Assert.Equal((VersionState.Failed, "sign-in refused"), (auth.State, auth.Reason));
        Assert.Equal((VersionState.Failed, "Connection refused by host", "1.0.4"), (offline.State, offline.Reason, offline.Current));
    }

    [Fact]
    public void Given_an_available_update_When_the_tooltip_is_made_Then_it_names_current_and_latest_or_the_commit_count()
    {
        var named = MachineVersionStatus.From(UpdateParse.Check(JsonNode.Parse(Behind)));
        var counted = new MachineVersionStatus(VersionState.Available, "1.0.3", Behind: 5);
        var one = new MachineVersionStatus(VersionState.Available, "1.0.3", Behind: 1);
        var unknown = new MachineVersionStatus(VersionState.Available, null);

        Assert.Equal("Hermes update available: 1.0.3+12 → 1.0.4", named.Tooltip("M"));
        Assert.Equal("Hermes update available: 1.0.3 → 5 newer commits", counted.Tooltip("M"));
        Assert.Equal("Hermes update available: 1.0.3 → 1 newer commit", one.Tooltip("M"));
        Assert.Equal("Hermes update available: a newer build", unknown.Tooltip("M"));
        Assert.Null(new MachineVersionStatus(VersionState.UpToDate).Tooltip("M"));
    }

    [Theory]
    [InlineData("v1.0.4", "1.0.4")]
    [InlineData("1.0.4+12.gabc123", "1.0.4+12")]
    [InlineData("1.0.4+12.gabc123.dirty", "1.0.4+12")]
    [InlineData(" 1.0.4 ", "1.0.4")]
    [InlineData("unknown", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Given_a_version_string_When_shortened_Then_it_loses_the_v_and_the_commit(string? raw, string? expected) =>
        Assert.Equal(expected, HermesVersion.Short(raw));

    [Theory]
    [InlineData("0.9.9", "1.0.0", true)]
    [InlineData("1.0.0", "1.0.0", false)]
    [InlineData("1.0.4+12.gabc", "1.0.0", false)]
    [InlineData("1.1.0", "1.0.9", false)]
    [InlineData("1.0.9", "1.1.0", true)]
    [InlineData("1.0.0", "1.0.1", true)]
    [InlineData("2026.8.27", "1.0.0", true)]
    [InlineData("git.abc123", "1.0.0", false)]
    [InlineData(null, "1.0.0", false)]
    [InlineData("2.0.0", "1.0.0", false)]
    public void Given_two_versions_When_compared_Then_the_date_numbered_releases_are_older_than_every_1x_and_a_tagless_build_is_not_judged(string? version, string minimum, bool below) =>
        Assert.Equal(below, HermesVersion.IsBelow(version, minimum));

    [Theory]
    [InlineData(1, true, "Waiting for 1 running chat…")]
    [InlineData(3, true, "Waiting for 3 running chats…")]
    [InlineData(1, false, "Waiting for 1 running task…")]
    [InlineData(2, false, "Waiting for 2 running tasks…")]
    public void Given_running_work_When_worded_Then_chats_and_tasks_are_counted_in_the_singular_or_plural(int count, bool chats, string expected) =>
        Assert.Equal(expected, UpdateWording.Waiting(count, chats));

    [Fact]
    public void Given_the_other_routes_When_parsed_Then_each_field_is_read_by_its_gateway_name()
    {
        var work = UpdateParse.Work(JsonNode.Parse("""{"active_work":[{"kind":"chat","title":"Fix build","profile":"coder","waiting_for_user":true},{"kind":"cron"}],"count":2}"""));
        var receipt = UpdateParse.ReceiptRoute(JsonNode.Parse("""{"receipt":{"steps":[]},"summary":{"outcome":"success","started_at":"a","finished_at":"b","action_id":"x1","post_version":"1.0.4","followups":[{"step":"plugins","reason":"r"}],"user_action":{"step":"stash","reason":"Restore your stash."}}}"""));
        var status = UpdateParse.Status(JsonNode.Parse("""{"running":true,"exit_code":null,"action_id":"x1","lines":["a","","b "],"waiting_for_idle":true,"can_cancel":true,"cancelling":true,"cancelled":false,"wait_remaining_s":42,"active_work":[{"kind":"chat"}]}"""));
        var start = UpdateParse.Start(JsonNode.Parse("""{"ok":false,"message":"Managed.","update_command":"","error":"x"}"""));

        Assert.Equal(2, work.Count);
        Assert.True(work.Units[0].IsChat);
        Assert.True(work.Units[0].WaitingForUser);
        Assert.False(work.Units[1].IsChat);
        Assert.Equal(("success", "x1", "1.0.4", true), (receipt!.Outcome, receipt.ActionId, receipt.PostVersion, receipt.Finished));
        Assert.Equal(["plugins"], receipt.Followups);
        Assert.Equal("Restore your stash.", receipt.UserAction);
        Assert.Equal((true, 42, "b", 1), (status.Running, status.WaitRemainingSeconds, status.LastLine, status.ActiveWork.Count));
        Assert.True(status.WaitingForIdle && status.CanCancel && status.Cancelling);
        Assert.False(status.Cancelled);
        Assert.Equal((false, "Managed."), (start.Ok, start.Message));
        Assert.True(UpdateParse.Start(JsonNode.Parse("""{"ok":true,"already_running":true,"action_id":"a"}""")).AlreadyRunning);
        Assert.False(UpdateParse.Start(JsonNode.Parse("""{"ok":true,"action_id":"a"}""")).AlreadyRunning);
    }

    [Theory]
    [InlineData("chat", true)]
    [InlineData("session", true)]
    [InlineData("managed", true)]
    [InlineData("cron", false)]
    [InlineData("delegation", false)]
    [InlineData("process", false)]
    public void Given_a_unit_of_active_work_When_classified_Then_only_chat_turns_count_as_chats(string kind, bool chat) =>
        Assert.Equal(chat, new ActiveWorkUnit(kind, null, null, false).IsChat);

    [Theory]
    [InlineData(404)]
    [InlineData(405)]
    public void Given_a_route_the_gateway_does_not_have_When_checked_Then_it_is_too_old_whichever_missing_route_answer_it_gives(int code) =>
        Assert.Equal(VersionState.TooOld, MachineVersionStatus.From(new GatewayRpcException("GET /x", code, "Nope"), null).State);

    [Fact]
    public void Given_the_desktop_wording_When_used_Then_each_line_reads_as_hermes_desktop_words_it()
    {
        Assert.Equal("v1.0.3", UpdateWording.Version("1.0.3"));
        Assert.Equal("Update available (v1.0.3 → v1.0.4)", UpdateWording.AvailableMove("1.0.3", "1.0.4"));
        Assert.Equal("Update Studio?", UpdateWording.ConfirmTitle("Studio"));
        Assert.Equal("Update this device?", UpdateWording.ConfirmTitle("This device"));
        Assert.Equal("Hermes on this device is too old for updating from Mercury; update to ≥ 1.0.0", UpdateWording.TooOld("This device", "updating from Mercury", "1.0.0"));
        Assert.Equal("Hermes updates and restarts on this machine. Chats running on it stop until it is back.", UpdateWording.ConfirmDescription);
        Assert.Equal(("Checking version…", "Version unknown", "Up to date", "Update available", "Update", "Updating…"),
            (UpdateWording.Checking, UpdateWording.Unknown, UpdateWording.UpToDate, UpdateWording.UpdateAvailable, UpdateWording.Update, UpdateWording.Updating));
        Assert.Equal("Couldn’t check: no answer", UpdateWording.CheckFailed("no answer"));
        Assert.Equal("Updated, but still owed: a, b. Re-run `hermes update` on the machine to finish them.", UpdateWording.Owed("a, b"));
        Assert.Equal(("Stable releases", "Canary", "Every commit", "weird"), (UpdateWording.ChannelLabel("stable"), UpdateWording.ChannelLabel("canary"), UpdateWording.ChannelLabel("main"), UpdateWording.ChannelLabel("weird")));
        Assert.Equal("The update has already started applying and can no longer be cancelled.", UpdateWording.CancelUnavailable);
        Assert.Equal(("Cancel update", "Cancelling…"), (UpdateWording.CancelUpdate, UpdateWording.Cancelling));
    }

    [Fact]
    public void Given_a_receipt_still_running_or_without_a_finish_When_asked_Then_it_proves_nothing()
    {
        var running = UpdateParse.Receipt(JsonNode.Parse("""{"outcome":"running","started_at":"a","finished_at":"b"}"""));
        var unfinished = UpdateParse.Receipt(JsonNode.Parse("""{"outcome":"success","started_at":"a","finished_at":null}"""));

        Assert.False(running!.Finished);
        Assert.False(unfinished!.Finished);
    }
}

public class HermesUpdateClientTests
{
    [Fact]
    public async Task Given_the_read_routes_When_called_Then_only_gets_go_out_to_the_documented_paths()
    {
        // Given
        var rest = new ScriptedRest()
            .On("GET", "/api/hermes/update/check", """{"current_version":"1.0.4","behind":0,"can_apply":true}""")
            .On("GET", "/api/hermes/update/active-work", """{"active_work":[],"count":0}""")
            .On("GET", "/api/hermes/update/receipt", """{"receipt":{},"summary":{"outcome":"success"}}""")
            .On("GET", "/api/actions/hermes-update/status", """{"running":false,"exit_code":0,"lines":[]}""")
            .On("GET", "/api/status", """{"version":"1.0.4"}""");
        var client = new HermesUpdateClient(rest);

        // When
        await client.CheckAsync();
        await client.CheckAsync(force: true);
        await client.ActiveWorkAsync();
        await client.ReceiptAsync();
        await client.StatusAsync("a b");
        await client.StatusAsync(null);
        var version = await client.StatusVersionAsync();

        // Then
        Assert.All(rest.Calls, c => Assert.Equal("GET", c.Method));
        Assert.Equal(
        [
            "/api/hermes/update/check", "/api/hermes/update/check?force=true", "/api/hermes/update/active-work", "/api/hermes/update/receipt",
            "/api/actions/hermes-update/status?lines=200&action_id=a%20b", "/api/actions/hermes-update/status?lines=200", "/api/status",
        ], rest.Calls.Select(c => c.Path));
        Assert.Equal("1.0.4", version);
    }

    [Fact]
    public async Task Given_no_update_has_run_When_the_receipt_is_read_Then_the_404_is_no_receipt_not_an_error()
    {
        var rest = new ScriptedRest().On("GET", "/api/hermes/update/receipt", new GatewayRpcException("GET /api/hermes/update/receipt", 404, "No update receipt found"));

        Assert.Null(await new HermesUpdateClient(rest).ReceiptAsync());
    }

    [Fact]
    public async Task Given_a_receipt_route_that_fails_otherwise_When_read_Then_the_error_surfaces()
    {
        var rest = new ScriptedRest().On("GET", "/api/hermes/update/receipt", new GatewayRpcException("GET /api/hermes/update/receipt", 500, "boom"));

        await Assert.ThrowsAsync<GatewayRpcException>(() => new HermesUpdateClient(rest).ReceiptAsync());
    }

    [Fact]
    public async Task Given_the_write_routes_When_called_Then_start_cancel_and_channel_send_the_gateways_bodies()
    {
        // Given
        var rest = new ScriptedRest()
            .On("POST", "/api/hermes/update", """{"ok":true,"pid":1,"name":"hermes-update","action_id":"abc"}""")
            .On("POST", "/api/hermes/update/cancel", """{"ok":true,"cancelled":true,"pending_exit":true}""")
            .On("POST", "/api/hermes/update/channel", """{"current_version":"1.0.4","behind":0,"can_apply":true,"channel":"canary"}""");
        var client = new HermesUpdateClient(rest);

        // When
        var start = await client.StartAsync();
        var cancel = await client.CancelAsync("abc");
        var channel = await client.SetChannelAsync("canary");

        // Then
        Assert.Equal(("abc", true), (start.ActionId, start.Ok));
        Assert.True(cancel.PendingExit);
        Assert.Equal("canary", channel.Channel);
        Assert.Equal(
        [
            ("POST", "/api/hermes/update", "{}"), ("POST", "/api/hermes/update/cancel", """{"action_id":"abc"}"""),
            ("POST", "/api/hermes/update/channel", """{"channel":"canary"}"""),
        ], rest.Calls);
    }
}

public class UpdateSettingsCatalogTests
{
    [Fact]
    public void Given_the_settings_catalog_When_searched_for_update_Then_the_machines_version_row_is_found_and_about_no_longer_repeats_it()
    {
        // Given / When
        var sections = Mercury.Core.Settings.SettingsSearch.Filter(Mercury.Core.Settings.SettingsCatalog.Areas, "upgrade");
        var rows = sections.SelectMany(s => s.Panels).SelectMany(p => p.Rows).Select(r => r.Key).ToList();

        // Then
        Assert.Equal(["machine-versions"], rows);
        Assert.Equal(["machines"], sections.Select(s => s.Area.Key));
        Assert.DoesNotContain(Mercury.Core.Settings.SettingsCatalog.Find("about")!.Panels.SelectMany(p => p.Rows), r => r.Key == "version-hermes");
    }
}
