using System.Text.Json.Nodes;
using Mercury.Core.Groups.Requests;
using Mercury.Core.Groups.Store;

namespace Mercury.Tests;

public class CollabRequestTests
{
    private const string Home = "/home";
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    private static string Json(string id, string kind, string args, string group = "Studio", string profile = "helper", string? at = null, int version = 1) =>
        $$"""{"version":{{version}},"id":"{{id}}","kind":"{{kind}}","group":"{{group}}","group_id":"studio-1a2b3c","verified":true,"args":{{args}},"asker":{"profile":"{{profile}}","session_id":"s1","task_id":"t1"},"created_at":"{{at ?? Now.ToString("yyyy-MM-ddTHH:mm:ssZ")}}"}""";

    private static string NewMember(string id = "cr-aaaaaaa1") => Json(id, "add_member_new", """{"machine":"Moon","name":"studio-moon","clone_from":"default","tags":["linux","x64"],"instructions":"Be brief."}""");

    private static StoreMachine M(string id, MemoryMachineFiles files, bool online = true) => new(id, id.ToUpperInvariant(), id, false, online, files);

    private sealed class Runner : ICollabRequestRunner
    {
        public List<CollabRequest> Ran { get; } = [];

        public CollabRunResult Result { get; set; } = new(true, "Added studio-moon to Studio.");

        public Exception? Throws { get; set; }

        public Func<Task>? During { get; set; }

        public async Task<CollabRunResult> RunAsync(CollabRequest request, CancellationToken ct)
        {
            Ran.Add(request);
            if (During is not null) await During();
            if (Throws is not null) throw Throws;
            return Result;
        }
    }

    private static (CollabRequestEngine Engine, Runner Runner, MemoryMachineFiles Files) Setup(string? request = null, string id = "cr-aaaaaaa1")
    {
        var files = new MemoryMachineFiles(Home);
        var runner = new Runner();
        if (request is not null) files.Put(CollabRequestFiles.Request(Home, id), request);
        var engine = new CollabRequestEngine(() => [M("moon", files)], runner, () => new InstanceIdentity("inst-1", "Mercury on Test"), () => Now);
        return (engine, runner, files);
    }

    // ---- the request file ----

    [Fact]
    public void Given_a_new_member_request_When_parsed_Then_the_asker_the_group_and_the_member_are_read()
    {
        // Given / When
        var r = CollabRequestFiles.Parse(NewMember())!;
        // Then
        Assert.Equal(("cr-aaaaaaa1", CollabRequestKind.AddMemberNew, "Studio", "helper", "s1"), (r.Id, r.Kind, r.Group, r.AskerProfile, r.AskerSession));
        Assert.Equal(("Moon", "studio-moon", "default", null), (r.Member!.Machine, r.Member.Name, r.Member.CloneFrom, r.Member.Profile));
        Assert.Equal(["linux", "x64"], r.Member.Tags);
        Assert.Equal("Be brief.", r.Instructions);
        Assert.Equal(Now, r.CreatedAt);
    }

    [Fact]
    public void Given_a_removal_and_a_group_request_When_parsed_Then_their_own_fields_are_read()
    {
        // Given / When
        var remove = CollabRequestFiles.Parse(Json("cr-aaaaaaa2", "remove_member", """{"member":"Scribe","profile":"scribe","machine":"Tower"}"""))!;
        var create = CollabRequestFiles.Parse(Json("cr-aaaaaaa3", "create_group", """{"goal":"Ship","repo":"acme/x","members":[{"machine":"Moon","name":"fresh-moon"},{"machine":"Box","profile":"painter","tags":["windows"]}]}""", group: "Fresh"))!;
        // Then
        Assert.Equal(("Scribe", "scribe", "Tower"), (remove.RemoveName, remove.RemoveProfile, remove.RemoveMachine));
        Assert.Equal(("Fresh", "Ship", "acme/x"), (create.Group, create.Goal, create.Repo));
        Assert.Equal(2, create.Members.Count);
        Assert.Equal(("Box", "painter"), (create.Members[1].Machine, create.Members[1].Profile));
        Assert.Equal(["windows"], create.Members[1].Tags);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"version":2,"id":"cr-aaaaaaa1","kind":"add_member_new","group":"S","args":{"machine":"M"},"asker":{"profile":"p"}}""")]
    [InlineData("""{"version":1,"id":"cr-aaaaaaa1","kind":"delete_everything","group":"S","args":{},"asker":{"profile":"p"}}""")]
    [InlineData("""{"version":1,"id":"../evil","kind":"add_member_new","group":"S","args":{"machine":"M"},"asker":{"profile":"p"}}""")]
    [InlineData("""{"version":1,"id":"cr-aaaaaaa1","kind":"add_member_new","group":"","args":{"machine":"M"},"asker":{"profile":"p"}}""")]
    public void Given_a_file_that_is_not_a_request_Mercury_understands_When_parsed_Then_it_is_ignored(string text)
    {
        // Given / When / Then
        Assert.Null(CollabRequestFiles.Parse(text));
    }

    [Fact]
    public void Given_a_home_When_the_request_paths_are_built_Then_they_sit_in_the_requests_folder_apart_from_the_groups()
    {
        // Given / When / Then
        Assert.Equal("/home/mercury/requests/cr-aaaaaaa1.json", CollabRequestFiles.Request(Home, "cr-aaaaaaa1"));
        Assert.Equal(@"C:\h\mercury\requests\cr-aaaaaaa1.result.json", CollabRequestFiles.Result(@"C:\h", "cr-aaaaaaa1"));
        Assert.Equal("/home/mercury/requests", CollabRequestFiles.Folder(Home));
    }

    [Fact]
    public void Given_a_result_When_written_and_read_Then_the_state_reason_and_who_answered_round_trip()
    {
        // Given / When
        var text = CollabRequestFiles.ResultJson("cr-aaaaaaa1", CollabRequestState.Declined, "Not now", new InstanceIdentity("inst-1", "Mercury on Test"), Now);
        var read = CollabRequestFiles.ParseResult(text);
        // Then
        Assert.Equal((CollabRequestState.Declined, "Not now"), (read!.State, read.Reason));
        Assert.Equal("declined", JsonNode.Parse(text)!["state"]!.ToString());
        Assert.Equal("Mercury on Test", JsonNode.Parse(text)!["by"]!.ToString());
    }

    // ---- what the person is told ----

    [Fact]
    public void Given_each_kind_When_described_Then_the_card_says_in_plain_words_what_will_happen()
    {
        // Given
        string Label(string m) => m == "moon" ? "Moon" : m;
        var created = CollabRequestFiles.Parse(NewMember())!;
        var existing = CollabRequestFiles.Parse(Json("cr-aaaaaaa2", "add_member_existing", """{"machine":"Moon","profile":"painter"}"""))!;
        var remove = CollabRequestFiles.Parse(Json("cr-aaaaaaa3", "remove_member", """{"member":"Scribe","profile":"scribe","machine":"Tower"}"""))!;
        var group = CollabRequestFiles.Parse(Json("cr-aaaaaaa4", "create_group", """{"goal":"Ship it","members":[{"machine":"Moon"},{"machine":"Box","profile":"painter"}]}""", group: "Fresh"))!;
        // When / Then
        Assert.Equal("Studio: create a new agent “studio-moon” on Moon (copied from default) and add it", CollabRequestWording.Describe(created, Label));
        Assert.Equal("Studio: add the existing agent “painter” on Moon", CollabRequestWording.Describe(existing, Label));
        Assert.Equal("Studio: remove Scribe from the group (the agent is not deleted)", CollabRequestWording.Describe(remove, Label));
        Assert.Equal("Create the group “Fresh” (Ship it) with 2 members: a new agent on Moon, the existing agent “painter” on Box", CollabRequestWording.Describe(group, Label));
    }

    [Fact]
    public void Given_a_new_agent_with_no_name_or_source_When_described_Then_it_says_a_new_agent_without_a_copy_note()
    {
        // Given
        var request = CollabRequestFiles.Parse(Json("cr-aaaaaaa1", "add_member_new", """{"machine":"Moon"}""", group: "kHost"))!;
        // When / Then
        Assert.Equal("kHost: create a new agent on Moon and add it", CollabRequestWording.Describe(request, m => m));
    }

    [Fact]
    public void Given_a_request_the_plugin_could_not_check_When_described_Then_the_card_says_mercury_checks_it_on_approval()
    {
        // Given
        var request = CollabRequestFiles.Parse(NewMember().Replace("\"verified\":true", "\"verified\":false"))!;
        // When / Then
        Assert.False(request.Verified);
        Assert.Contains("Not checked", CollabRequestWording.Caveat(request));
        Assert.Equal("", CollabRequestWording.Caveat(CollabRequestFiles.Parse(NewMember())!));
    }

    // ---- finding requests ----

    [Fact]
    public async Task Given_a_request_file_on_a_machine_When_refreshed_Then_it_is_pending_with_the_machine_it_was_found_on_and_nothing_runs()
    {
        // Given
        var (engine, runner, _) = Setup(NewMember());
        // When
        await engine.RefreshAsync();
        // Then
        var pending = Assert.Single(engine.Pending);
        Assert.Equal(("cr-aaaaaaa1", "moon", "MOON", CollabRequestPhase.Waiting), (pending.Request.Id, pending.MachineId, pending.MachineLabel, pending.Phase));
        Assert.Empty(runner.Ran);
    }

    [Fact]
    public async Task Given_no_requests_folder_When_refreshed_Then_nothing_is_pending_and_nothing_throws()
    {
        // Given
        var (engine, _, _) = Setup();
        // When
        await engine.RefreshAsync();
        // Then
        Assert.Empty(engine.Pending);
    }

    [Fact]
    public async Task Given_a_request_that_already_has_a_result_When_refreshed_Then_it_is_not_asked_again()
    {
        // Given
        var (engine, _, files) = Setup(NewMember());
        files.Put(CollabRequestFiles.Result(Home, "cr-aaaaaaa1"), CollabRequestFiles.ResultJson("cr-aaaaaaa1", CollabRequestState.Done, null, new InstanceIdentity("i", "n"), Now));
        // When
        await engine.RefreshAsync();
        // Then
        Assert.Empty(engine.Pending);
    }

    [Fact]
    public async Task Given_a_request_older_than_two_days_When_refreshed_Then_it_is_left_alone()
    {
        // Given
        var (engine, _, files) = Setup(Json("cr-aaaaaaa1", "add_member_new", """{"machine":"Moon"}""", at: Now.AddDays(-3).ToString("yyyy-MM-ddTHH:mm:ssZ")));
        // When
        await engine.RefreshAsync();
        // Then
        Assert.Empty(engine.Pending);
        Assert.Empty(files.Writes);
    }

    [Fact]
    public async Task Given_junk_beside_a_request_When_refreshed_Then_only_the_request_is_pending()
    {
        // Given
        var (engine, _, files) = Setup(NewMember());
        files.Put(CollabRequestFiles.Request(Home, "cr-bbbbbbb2"), "garbage");
        files.Put(Home + "/mercury/requests/notes.txt", "hello");
        // When
        await engine.RefreshAsync();
        // Then
        Assert.Equal(["cr-aaaaaaa1"], engine.Pending.Select(p => p.Request.Id));
    }

    [Fact]
    public async Task Given_two_machines_with_requests_and_one_offline_When_refreshed_Then_the_online_one_is_read_and_the_other_skipped_quietly()
    {
        // Given
        var a = new MemoryMachineFiles("/a");
        var b = new MemoryMachineFiles("/b") { Offline = true };
        a.Put(CollabRequestFiles.Request("/a", "cr-aaaaaaa1"), NewMember());
        var engine = new CollabRequestEngine(() => [M("a", a), M("b", b, online: false)], new Runner(), () => new InstanceIdentity("i", "n"), () => Now);
        // When
        await engine.RefreshAsync();
        // Then
        Assert.Equal(["a"], engine.Pending.Select(p => p.MachineId));
    }

    [Fact]
    public async Task Given_a_machine_that_fails_to_answer_When_refreshed_Then_the_others_are_still_read()
    {
        // Given
        var broken = new MemoryMachineFiles("/x") { Fail = (op, _) => op == "list" ? "boom" : null };
        var good = new MemoryMachineFiles("/g");
        good.Put(CollabRequestFiles.Request("/g", "cr-aaaaaaa1"), NewMember());
        var engine = new CollabRequestEngine(() => [M("x", broken), M("g", good)], new Runner(), () => new InstanceIdentity("i", "n"), () => Now);
        // When
        await engine.RefreshAsync();
        // Then
        Assert.Equal(["g"], engine.Pending.Select(p => p.MachineId));
    }

    [Fact]
    public async Task Given_a_pending_request_When_refreshed_twice_Then_it_is_listed_once_and_Changed_fires_only_for_the_first()
    {
        // Given
        var (engine, _, _) = Setup(NewMember());
        var changes = 0;
        engine.Changed += () => changes++;
        // When
        await engine.RefreshAsync();
        await engine.RefreshAsync();
        // Then
        Assert.Single(engine.Pending);
        Assert.Equal(1, changes);
    }

    [Fact]
    public async Task Given_a_pending_request_whose_file_disappears_When_refreshed_Then_it_is_no_longer_pending()
    {
        // Given
        var (engine, _, files) = Setup(NewMember());
        await engine.RefreshAsync();
        await files.DeleteAsync(CollabRequestFiles.Request(Home, "cr-aaaaaaa1"), false);
        // When
        await engine.RefreshAsync();
        // Then
        Assert.Empty(engine.Pending);
    }

    // ---- the person's answer ----

    [Fact]
    public async Task Given_a_pending_request_When_approved_Then_approved_is_written_before_the_work_and_done_after_it()
    {
        // Given
        var (engine, runner, files) = Setup(NewMember());
        await engine.RefreshAsync();
        string? midway = null;
        runner.During = () => { midway = files.Read(CollabRequestFiles.Result(Home, "cr-aaaaaaa1")); return Task.CompletedTask; };
        // When
        await engine.ApproveAsync("cr-aaaaaaa1");
        // Then
        Assert.Equal("approved", JsonNode.Parse(midway!)!["state"]!.ToString());
        var final = JsonNode.Parse(files.Read(CollabRequestFiles.Result(Home, "cr-aaaaaaa1"))!)!;
        Assert.Equal(("done", "Added studio-moon to Studio."), (final["state"]!.ToString(), final["reason"]!.ToString()));
        Assert.Equal("Mercury on Test", final["by"]!.ToString());
        Assert.Single(runner.Ran);
        Assert.Empty(engine.Pending);
        var done = Assert.Single(engine.Finished);
        Assert.Equal((CollabRequestState.Done, "Added studio-moon to Studio."), (done.State, done.Text));
    }

    [Fact]
    public async Task Given_a_pending_request_When_the_work_fails_Then_failed_and_the_reason_are_written()
    {
        // Given
        var (engine, runner, files) = Setup(NewMember());
        runner.Result = new CollabRunResult(false, "Moon is offline.");
        await engine.RefreshAsync();
        // When
        await engine.ApproveAsync("cr-aaaaaaa1");
        // Then
        var final = JsonNode.Parse(files.Read(CollabRequestFiles.Result(Home, "cr-aaaaaaa1"))!)!;
        Assert.Equal(("failed", "Moon is offline."), (final["state"]!.ToString(), final["reason"]!.ToString()));
        Assert.Equal(CollabRequestState.Failed, Assert.Single(engine.Finished).State);
    }

    [Fact]
    public async Task Given_a_runner_that_throws_When_approved_Then_the_request_fails_with_the_message_and_nothing_escapes()
    {
        // Given
        var (engine, runner, files) = Setup(NewMember());
        runner.Throws = new InvalidOperationException("kaboom");
        await engine.RefreshAsync();
        // When
        await engine.ApproveAsync("cr-aaaaaaa1");
        // Then
        var final = JsonNode.Parse(files.Read(CollabRequestFiles.Result(Home, "cr-aaaaaaa1"))!)!;
        Assert.Equal("failed", final["state"]!.ToString());
        Assert.Contains("kaboom", final["reason"]!.ToString());
    }

    [Fact]
    public async Task Given_a_pending_request_When_declined_Then_declined_is_written_with_the_reason_and_the_work_never_runs()
    {
        // Given
        var (engine, runner, files) = Setup(NewMember());
        await engine.RefreshAsync();
        // When
        await engine.DeclineAsync("cr-aaaaaaa1", "Not now");
        // Then
        var final = JsonNode.Parse(files.Read(CollabRequestFiles.Result(Home, "cr-aaaaaaa1"))!)!;
        Assert.Equal(("declined", "Not now"), (final["state"]!.ToString(), final["reason"]!.ToString()));
        Assert.Empty(runner.Ran);
        Assert.Empty(engine.Pending);
    }

    [Fact]
    public async Task Given_another_mercury_answered_first_When_approved_Then_nothing_runs_and_the_card_says_so()
    {
        // Given
        var (engine, runner, files) = Setup(NewMember());
        await engine.RefreshAsync();
        files.Put(CollabRequestFiles.Result(Home, "cr-aaaaaaa1"), CollabRequestFiles.ResultJson("cr-aaaaaaa1", CollabRequestState.Declined, "No", new InstanceIdentity("other", "Mercury on Other"), Now));
        // When
        await engine.ApproveAsync("cr-aaaaaaa1");
        // Then
        Assert.Empty(runner.Ran);
        Assert.Empty(engine.Pending);
        Assert.Contains("Mercury on Other", Assert.Single(engine.Finished).Text);
    }

    [Fact]
    public async Task Given_an_approve_pressed_twice_When_the_first_is_still_running_Then_the_work_runs_once()
    {
        // Given
        var (engine, runner, _) = Setup(NewMember());
        await engine.RefreshAsync();
        var gate = new TaskCompletionSource();
        runner.During = () => gate.Task;
        // When
        var first = engine.ApproveAsync("cr-aaaaaaa1");
        await engine.ApproveAsync("cr-aaaaaaa1");
        Assert.Equal(CollabRequestPhase.Running, Assert.Single(engine.Pending).Phase);
        gate.SetResult();
        await first;
        // Then
        Assert.Single(runner.Ran);
    }

    [Fact]
    public async Task Given_the_machine_cannot_be_written_to_When_approved_Then_nothing_runs_and_the_card_stays_with_the_problem()
    {
        // Given
        var (engine, runner, files) = Setup(NewMember());
        await engine.RefreshAsync();
        files.Fail = (op, _) => op == "write" ? "disk full" : null;
        // When
        await engine.ApproveAsync("cr-aaaaaaa1");
        // Then
        Assert.Empty(runner.Ran);
        var pending = Assert.Single(engine.Pending);
        Assert.Contains("disk full", pending.Problem);
        Assert.Equal(CollabRequestPhase.Waiting, pending.Phase);
    }

    [Fact]
    public async Task Given_the_final_result_cannot_be_written_When_the_work_is_done_Then_the_card_still_reports_it_and_says_the_asker_wasnt_told()
    {
        // Given
        var (engine, runner, files) = Setup(NewMember());
        await engine.RefreshAsync();
        runner.During = () => { files.Fail = (op, _) => op == "write" ? "disk full" : null; return Task.CompletedTask; };
        // When
        await engine.ApproveAsync("cr-aaaaaaa1");
        // Then
        var done = Assert.Single(engine.Finished);
        Assert.Equal(CollabRequestState.Done, done.State);
        Assert.Contains("couldn't tell", done.Text);
    }

    [Fact]
    public async Task Given_a_finished_card_When_dismissed_Then_it_is_gone()
    {
        // Given
        var (engine, _, _) = Setup(NewMember());
        await engine.RefreshAsync();
        await engine.ApproveAsync("cr-aaaaaaa1");
        // When
        engine.Dismiss("cr-aaaaaaa1");
        // Then
        Assert.Empty(engine.Finished);
    }

    [Fact]
    public async Task Given_an_answered_request_When_refreshed_again_Then_it_does_not_come_back()
    {
        // Given
        var (engine, _, _) = Setup(NewMember());
        await engine.RefreshAsync();
        await engine.DeclineAsync("cr-aaaaaaa1", null);
        // When
        await engine.RefreshAsync();
        // Then
        Assert.Empty(engine.Pending);
    }

    [Fact]
    public async Task Given_a_decline_without_a_reason_When_written_Then_the_reason_says_the_user_declined()
    {
        // Given
        var (engine, _, files) = Setup(NewMember());
        await engine.RefreshAsync();
        // When
        await engine.DeclineAsync("cr-aaaaaaa1", null);
        // Then
        Assert.Equal("The user declined it.", JsonNode.Parse(files.Read(CollabRequestFiles.Result(Home, "cr-aaaaaaa1"))!)!["reason"]!.ToString());
    }

    [Fact]
    public async Task Given_a_machine_marked_offline_with_a_readable_folder_When_refreshed_Then_it_is_not_read()
    {
        // Given
        var files = new MemoryMachineFiles("/a");
        files.Put(CollabRequestFiles.Request("/a", "cr-aaaaaaa1"), NewMember());
        var engine = new CollabRequestEngine(() => [M("a", files, online: false)], new Runner(), () => new InstanceIdentity("i", "n"), () => Now);
        // When
        await engine.RefreshAsync();
        // Then
        Assert.Empty(engine.Pending);
    }

    [Fact]
    public async Task Given_an_answered_request_whose_result_file_is_later_removed_When_refreshed_Then_it_is_still_not_asked_again()
    {
        // Given
        var (engine, _, files) = Setup(NewMember());
        await engine.RefreshAsync();
        await engine.ApproveAsync("cr-aaaaaaa1");
        await files.DeleteAsync(CollabRequestFiles.Result(Home, "cr-aaaaaaa1"), false);
        // When
        await engine.RefreshAsync();
        // Then
        Assert.Empty(engine.Pending);
    }

    [Fact]
    public async Task Given_more_than_five_answered_requests_When_finished_Then_only_the_newest_five_cards_stay()
    {
        // Given
        var (engine, _, files) = Setup();
        for (var i = 1; i <= 6; i++) files.Put(CollabRequestFiles.Request(Home, $"cr-0000000{i}"), NewMember($"cr-0000000{i}"));
        await engine.RefreshAsync();
        // When
        for (var i = 1; i <= 6; i++) await engine.ApproveAsync($"cr-0000000{i}");
        // Then
        Assert.Equal(["cr-00000002", "cr-00000003", "cr-00000004", "cr-00000005", "cr-00000006"], engine.Finished.Select(f => f.Request.Id));
    }

    [Fact]
    public void Given_a_request_without_a_verified_key_When_parsed_Then_it_counts_as_checked()
    {
        // Given
        var text = NewMember().Replace("\"verified\":true,", "");
        // When / Then
        Assert.True(CollabRequestFiles.Parse(text)!.Verified);
    }

    [Fact]
    public void Given_tags_in_mixed_case_When_parsed_Then_they_are_lower_case()
    {
        // Given
        var text = NewMember().Replace("\"linux\"", "\"Linux\"");
        // When / Then
        Assert.Equal(["linux", "x64"], CollabRequestFiles.Parse(text)!.Member!.Tags);
    }

    [Fact]
    public void Given_a_removal_without_a_member_When_parsed_Then_it_is_ignored()
    {
        // Given / When / Then
        Assert.Null(CollabRequestFiles.Parse(Json("cr-aaaaaaa2", "remove_member", """{"profile":"scribe","machine":"Tower"}""")));
    }

    [Fact]
    public void Given_a_result_with_a_state_nobody_writes_When_parsed_Then_it_is_ignored()
    {
        // Given / When / Then
        Assert.Null(CollabRequestFiles.ParseResult("""{"state":"banana"}"""));
        Assert.Equal(CollabRequestState.Approved, CollabRequestFiles.ParseResult("""{"state":"approved"}""")!.State);
    }

    [Fact]
    public async Task Given_a_pending_request_When_declined_Then_the_result_file_says_declined_not_another_state()
    {
        // Given
        var (engine, _, files) = Setup(NewMember());
        await engine.RefreshAsync();
        // When
        await engine.DeclineAsync("cr-aaaaaaa1", "No");
        // Then
        Assert.Equal(CollabRequestState.Declined, CollabRequestFiles.ParseResult(files.Read(CollabRequestFiles.Result(Home, "cr-aaaaaaa1")))!.State);
    }
}
