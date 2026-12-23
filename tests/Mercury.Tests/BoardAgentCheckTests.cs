using System.Text.Json.Nodes;
using Mercury.Core.Groups.Board;

namespace Mercury.Tests;

/// <summary>One board-check job per agent, covering every group the agent is in; the older per-group jobs are retired without a gap
/// (the new job exists first) and without both delivering (the new script stays quiet while an older one is set up).</summary>
public class BoardAgentCheckTests
{
    private const string Studio = "studio-1a2b3c";
    private const string Garden = "garden-9f8e7d";

    private static BoardConfig Config(int every = 2, string project = "12") => new(BoardKind.Vikunja, "https://board.example", project, every,
        new Dictionary<string, string> { ["ada@studio"] = "ada-board" });

    private static BoardGroup GroupOf(string id, string name, BoardConfig? config = null) => new(id, name, config ?? Config());

    private static BoardScriptValues ValuesOf(string id, string name, BoardConfig? config = null, string user = "ada-board") =>
        new(id, name, BoardKind.Vikunja, "https://board.example", (config ?? Config()).Project, user, (config ?? Config()).EveryMinutes);

    /// <summary>Ada is in both groups: <paramref name="boards"/> is what Mercury knows of her boards (this group included).</summary>
    private static BoardTarget Ada(params BoardScriptValues[] boards) => new("ada@studio", "Ada", "ada", "studio", "Studio", true, "ada-board") { Boards = boards };

    private static readonly Dictionary<string, string> AdaToken = new() { ["ada@studio"] = "tok-ada" };

    private sealed class World
    {
        public MemoryBoardRest Studio { get; } = new("/home/u/.hermes", "ada");

        public BoardWatchClient? Client(string host) => host == "studio" ? new BoardWatchClient(Studio, true) : null;

        public const string ScriptsDir = "/home/u/.hermes/profiles/ada/scripts/";

        public string AgentScript => Studio.Files[ScriptsDir + BoardNames.AgentScriptFile];

        public IEnumerable<string> Names => Studio.Jobs("ada").Select(j => j["name"]!.ToString());

        /// <summary>The older per-group set-up: its script, its job and its token, as the previous Mercury left them.</summary>
        public async Task SetUpLegacyAsync(string id, bool token = true, bool script = true)
        {
            Studio.Dirs.Add(ScriptsDir.TrimEnd('/'));
            Studio.Files[ScriptsDir + BoardNames.LegacyScriptFile(id)] = "# mercury-board-watch v3\n";
            await Studio.SendAsync(HttpMethod.Post, "/api/cron/jobs?profile=ada", new JsonObject
            {
                ["name"] = BoardNames.LegacyJobName(id), ["schedule"] = "every 2m", ["script"] = BoardNames.LegacyScriptFile(id), ["no_agent"] = true,
                ["deliver"] = "bot-chat", ["wrap_response"] = false,
            }, null);
            if (!script) Studio.Files.Remove(ScriptsDir + BoardNames.LegacyScriptFile(id));
            if (token) Studio.Env("ada")[BoardNames.TokenEnv(id)] = "tok-" + id;
            Studio.Passthrough("ada").AddRange(BoardNames.EnvNames(id).Where(n => !Studio.Passthrough("ada").Contains(n)));
        }
    }

    private static IEnumerable<BoardStepKind> Kinds(BoardMemberPlan p) => p.Steps.Select(s => s.Kind);

    [Fact]
    public async Task Given_an_agent_in_two_groups_with_boards_set_up_When_the_second_is_set_up_Then_one_script_and_one_job_cover_both()
    {
        // Given: Garden is already set up on Ada's machine (its token is there)
        var world = new World();
        world.Studio.Env("ada")[BoardNames.TokenEnv(Garden)] = "tok-garden";
        var boards = new[] { ValuesOf(Studio, "Studio"), ValuesOf(Garden, "Garden") };

        // When
        var plan = await BoardWatch.PlanSetupAsync(GroupOf(Studio, "Studio"), [Ada(boards)], AdaToken, world.Client);
        await BoardWatch.ApplyAsync(plan, GroupOf(Studio, "Studio"), AdaToken, world.Client);

        // Then
        Assert.Equal(BoardNames.AgentJobName, Assert.Single(world.Names));
        var script = world.AgentScript;
        Assert.Contains("\\u0022id\\u0022:\\u0022garden-9f8e7d\\u0022", script.Replace("\\\"", "\\u0022", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("studio-1a2b3c", script, StringComparison.Ordinal);
        Assert.True(BoardScript.IsCurrent(script, boards));
    }

    [Fact]
    public async Task Given_another_group_whose_board_is_not_set_up_on_the_machine_When_planned_Then_it_is_left_out_of_the_script()
    {
        // Given: no token for Garden and no older job
        var world = new World();
        var boards = new[] { ValuesOf(Studio, "Studio"), ValuesOf(Garden, "Garden") };

        // When
        var plan = await BoardWatch.PlanSetupAsync(GroupOf(Studio, "Studio"), [Ada(boards)], AdaToken, world.Client);
        await BoardWatch.ApplyAsync(plan, GroupOf(Studio, "Studio"), AdaToken, world.Client);

        // Then
        Assert.True(BoardScript.IsCurrent(world.AgentScript, [ValuesOf(Studio, "Studio")]));
        Assert.DoesNotContain("garden-9f8e7d", world.AgentScript, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Given_two_groups_with_different_intervals_When_set_up_Then_the_one_job_runs_at_the_shorter()
    {
        // Given
        var world = new World();
        world.Studio.Env("ada")[BoardNames.TokenEnv(Garden)] = "tok-garden";
        var slow = Config(every: 10);
        var boards = new[] { ValuesOf(Studio, "Studio", slow), ValuesOf(Garden, "Garden", Config(every: 3)) };

        // When
        var plan = await BoardWatch.PlanSetupAsync(GroupOf(Studio, "Studio", slow), [Ada(boards)], AdaToken, world.Client);
        await BoardWatch.ApplyAsync(plan, GroupOf(Studio, "Studio", slow), AdaToken, world.Client);

        // Then
        Assert.Equal(3, world.Studio.Jobs("ada")[0]["schedule"]!["minutes"]!.GetValue<int>());
    }

    [Fact]
    public async Task Given_older_per_group_jobs_When_set_up_Then_the_new_job_exists_before_each_older_job_goes_and_a_script_goes_after_its_job()
    {
        // Given: Studio and Garden each had their own job, script and token
        var world = new World();
        await world.SetUpLegacyAsync(Studio);
        await world.SetUpLegacyAsync(Garden);
        var boards = new[] { ValuesOf(Studio, "Studio"), ValuesOf(Garden, "Garden") };

        // When
        var plan = await BoardWatch.PlanSetupAsync(GroupOf(Studio, "Studio"), [Ada(boards)], new Dictionary<string, string>(), world.Client);
        var before = world.Studio.Calls.Count;
        var results = await BoardWatch.ApplyAsync(plan, GroupOf(Studio, "Studio"), new Dictionary<string, string>(), world.Client);

        // Then: the plan lists the retirements last, and the writes happen in exactly that order
        Assert.Equal(BoardOutcome.Done, Assert.Single(results).Outcome);
        Assert.Equal([BoardStepKind.WriteScript, BoardStepKind.CreateJob, BoardStepKind.SetFailureDeliver, BoardStepKind.DeleteJob, BoardStepKind.DeleteScript,
            BoardStepKind.DeleteJob, BoardStepKind.DeleteScript], Kinds(plan.Members[0]));
        var writes = world.Studio.Calls.Skip(before).Where(c => c.Method != "GET").Select(c => $"{c.Method} {c.Path.Split('?')[0]}").ToList();
        Assert.Equal(["POST /api/fs/write-text", "POST /api/cron/jobs", "PUT /api/cron/jobs/*", "DELETE /api/cron/jobs/*", "DELETE /api/files", "DELETE /api/cron/jobs/*", "DELETE /api/files"],
            writes.Select(w => w.StartsWith("PUT /api/cron/jobs/", StringComparison.Ordinal) ? "PUT /api/cron/jobs/*" : w.StartsWith("DELETE /api/cron/jobs/", StringComparison.Ordinal) ? "DELETE /api/cron/jobs/*" : w));
        Assert.Equal(BoardNames.AgentJobName, Assert.Single(world.Names));
        Assert.DoesNotContain(world.Studio.Files.Keys, k => k.EndsWith(BoardNames.LegacyScriptFile(Studio), StringComparison.Ordinal));
        Assert.DoesNotContain(world.Studio.Files.Keys, k => k.EndsWith(BoardNames.LegacyScriptFile(Garden), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Given_an_older_job_for_a_group_the_agent_has_no_token_for_When_set_up_Then_the_older_job_is_still_retired_and_its_group_covered()
    {
        // Given: Garden's older job exists but its token was removed by hand
        var world = new World();
        await world.SetUpLegacyAsync(Garden, token: false);
        var boards = new[] { ValuesOf(Studio, "Studio"), ValuesOf(Garden, "Garden") };

        // When
        var plan = await BoardWatch.PlanSetupAsync(GroupOf(Studio, "Studio"), [Ada(boards)], AdaToken, world.Client);

        // Then: it stays watched (the agent had a job for it), so the new script carries it and the older job goes
        Assert.Contains(BoardStepKind.DeleteJob, Kinds(plan.Members[0]));
        await BoardWatch.ApplyAsync(plan, GroupOf(Studio, "Studio"), AdaToken, world.Client);
        Assert.Contains("garden-9f8e7d", world.AgentScript, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Given_a_set_up_agent_with_an_older_job_left_When_status_is_read_Then_it_is_outdated_until_the_older_job_is_retired()
    {
        // Given: the new job and script are current, an older job still exists
        var world = new World();
        var boards = new[] { ValuesOf(Studio, "Studio") };
        var plan = await BoardWatch.PlanSetupAsync(GroupOf(Studio, "Studio"), [Ada(boards)], AdaToken, world.Client);
        await BoardWatch.ApplyAsync(plan, GroupOf(Studio, "Studio"), AdaToken, world.Client);
        Assert.Equal(BoardWatchState.Watching, (await BoardWatch.StatusAsync(GroupOf(Studio, "Studio"), [Ada(boards)], world.Client))[0].State);
        await world.SetUpLegacyAsync(Studio, token: false);

        // When
        var status = await BoardWatch.StatusAsync(GroupOf(Studio, "Studio"), [Ada(boards)], world.Client);

        // Then
        Assert.Equal(BoardWatchState.Outdated, status[0].State);
    }

    [Fact]
    public async Task Given_an_agent_with_only_older_jobs_When_status_is_read_Then_it_is_outdated_not_unset()
    {
        // Given
        var world = new World();
        await world.SetUpLegacyAsync(Studio);

        // When
        var status = await BoardWatch.StatusAsync(GroupOf(Studio, "Studio"), [Ada(ValuesOf(Studio, "Studio"))], world.Client);

        // Then
        Assert.Equal(BoardWatchState.Outdated, status[0].State);
        Assert.True(status[0].TokenSet);
    }

    [Fact]
    public async Task Given_two_groups_set_up_When_one_is_removed_Then_the_script_is_rewritten_without_it_and_the_job_stays()
    {
        // Given
        var world = new World();
        world.Studio.Env("ada")[BoardNames.TokenEnv(Garden)] = "tok-garden";
        var boards = new[] { ValuesOf(Studio, "Studio"), ValuesOf(Garden, "Garden") };
        var setup = await BoardWatch.PlanSetupAsync(GroupOf(Studio, "Studio"), [Ada(boards)], AdaToken, world.Client);
        await BoardWatch.ApplyAsync(setup, GroupOf(Studio, "Studio"), AdaToken, world.Client);

        // When
        var plan = await BoardWatch.PlanRemovalAsync(GroupOf(Studio, "Studio"), [Ada(boards)], world.Client);
        await BoardWatch.ApplyAsync(plan, GroupOf(Studio, "Studio"), new Dictionary<string, string>(), world.Client);

        // Then
        Assert.Equal([BoardStepKind.WriteScript, BoardStepKind.RemoveToken, BoardStepKind.RemovePassthrough], Kinds(plan.Members[0]));
        Assert.Equal(BoardNames.AgentJobName, Assert.Single(world.Names));
        Assert.True(BoardScript.IsCurrent(world.AgentScript, [ValuesOf(Garden, "Garden")]));
        Assert.False(world.Studio.Env("ada").ContainsKey(BoardNames.TokenEnv(Studio)));
        Assert.True(world.Studio.Env("ada").ContainsKey(BoardNames.TokenEnv(Garden)));
    }

    [Fact]
    public async Task Given_two_groups_set_up_When_the_removed_group_had_the_shorter_interval_Then_the_job_slows_to_the_remaining_one()
    {
        // Given
        var world = new World();
        world.Studio.Env("ada")[BoardNames.TokenEnv(Garden)] = "tok-garden";
        var boards = new[] { ValuesOf(Studio, "Studio", Config(every: 2)), ValuesOf(Garden, "Garden", Config(every: 9)) };
        var setup = await BoardWatch.PlanSetupAsync(GroupOf(Studio, "Studio"), [Ada(boards)], AdaToken, world.Client);
        await BoardWatch.ApplyAsync(setup, GroupOf(Studio, "Studio"), AdaToken, world.Client);

        // When
        var plan = await BoardWatch.PlanRemovalAsync(GroupOf(Studio, "Studio"), [Ada(boards)], world.Client);
        await BoardWatch.ApplyAsync(plan, GroupOf(Studio, "Studio"), new Dictionary<string, string>(), world.Client);

        // Then
        Assert.Contains(BoardStepKind.UpdateJob, Kinds(plan.Members[0]));
        Assert.Equal(9, world.Studio.Jobs("ada")[0]["schedule"]!["minutes"]!.GetValue<int>());
    }

    [Fact]
    public async Task Given_the_last_group_removed_When_applied_Then_the_job_and_script_go_and_an_older_job_for_it_goes_too()
    {
        // Given: set up, and an older job for the same group came back
        var world = new World();
        var boards = new[] { ValuesOf(Studio, "Studio") };
        var setup = await BoardWatch.PlanSetupAsync(GroupOf(Studio, "Studio"), [Ada(boards)], AdaToken, world.Client);
        await BoardWatch.ApplyAsync(setup, GroupOf(Studio, "Studio"), AdaToken, world.Client);
        await world.SetUpLegacyAsync(Studio, token: false);

        // When
        var plan = await BoardWatch.PlanRemovalAsync(GroupOf(Studio, "Studio"), [Ada(boards)], world.Client);
        await BoardWatch.ApplyAsync(plan, GroupOf(Studio, "Studio"), new Dictionary<string, string>(), world.Client);

        // Then
        Assert.Empty(world.Studio.Jobs("ada"));
        Assert.DoesNotContain(world.Studio.Files.Keys, k => k.Contains("board", StringComparison.Ordinal) && k.Contains("scripts/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Given_an_older_job_whose_script_is_already_gone_When_set_up_Then_only_the_job_is_retired()
    {
        // Given: an older job left behind with no script file
        var world = new World();
        await world.SetUpLegacyAsync(Studio, script: false);
        var boards = new[] { ValuesOf(Studio, "Studio") };

        // When
        var plan = await BoardWatch.PlanSetupAsync(GroupOf(Studio, "Studio"), [Ada(boards)], AdaToken, world.Client);

        // Then
        Assert.Equal(1, Kinds(plan.Members[0]).Count(k => k == BoardStepKind.DeleteJob));
        Assert.DoesNotContain(BoardStepKind.DeleteScript, Kinds(plan.Members[0]));
    }

    [Fact]
    public async Task Given_another_group_still_on_its_older_job_When_this_group_is_removed_Then_that_older_job_is_left_alone()
    {
        // Given: Garden still has its own older job; Studio is on the agent's job
        var world = new World();
        await world.SetUpLegacyAsync(Garden);
        var boards = new[] { ValuesOf(Studio, "Studio"), ValuesOf(Garden, "Garden") };
        var setup = await BoardWatch.PlanSetupAsync(GroupOf(Studio, "Studio"), [Ada(ValuesOf(Studio, "Studio"))], AdaToken, world.Client);
        await BoardWatch.ApplyAsync(setup, GroupOf(Studio, "Studio"), AdaToken, world.Client);
        await world.SetUpLegacyAsync(Garden);

        // When
        var plan = await BoardWatch.PlanRemovalAsync(GroupOf(Studio, "Studio"), [Ada(boards)], world.Client);
        await BoardWatch.ApplyAsync(plan, GroupOf(Studio, "Studio"), new Dictionary<string, string>(), world.Client);

        // Then
        Assert.Contains(BoardNames.LegacyJobName(Garden), world.Names);
        Assert.Contains(world.Studio.Files.Keys, k => k.EndsWith(BoardNames.LegacyScriptFile(Garden), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Given_this_groups_token_not_on_the_machine_but_another_groups_is_When_removal_is_planned_Then_no_token_removal_is_listed()
    {
        // Given
        var world = new World();
        world.Studio.Env("ada")[BoardNames.TokenEnv(Garden)] = "tok-garden";
        var boards = new[] { ValuesOf(Studio, "Studio"), ValuesOf(Garden, "Garden") };

        // When
        var plan = await BoardWatch.PlanRemovalAsync(GroupOf(Studio, "Studio"), [Ada(boards)], world.Client);

        // Then
        Assert.DoesNotContain(BoardStepKind.RemoveToken, Kinds(plan.Members[0]));
    }

    [Fact]
    public async Task Given_only_another_groups_token_on_the_machine_When_status_is_read_Then_this_groups_token_reads_as_not_set()
    {
        // Given
        var world = new World();
        world.Studio.Env("ada")[BoardNames.TokenEnv(Garden)] = "tok-garden";
        await world.SetUpLegacyAsync(Garden);
        var boards = new[] { ValuesOf(Studio, "Studio"), ValuesOf(Garden, "Garden") };

        // When
        var status = await BoardWatch.StatusAsync(GroupOf(Studio, "Studio"), [Ada(boards)], world.Client);

        // Then
        Assert.False(status[0].TokenSet);
    }

    [Fact]
    public async Task Given_the_agent_job_name_When_it_could_clash_with_a_group_job_Then_it_never_does()
    {
        // The agent job's name has spaces and capitals, a group job's never does, so no group id can name it
        Assert.NotEqual(BoardNames.AgentJobName, BoardNames.LegacyJobName("check"));
        Assert.NotEqual(BoardNames.AgentScriptFile, BoardNames.LegacyScriptFile("agent-board-check"));
        await Task.CompletedTask;
    }

    [Fact]
    public void Given_boards_When_the_job_is_described_Then_it_is_the_one_script_only_job_into_the_bot_chat_at_the_shortest_interval()
    {
        // When
        var body = BoardWatch.JobBody([ValuesOf(Studio, "Studio", Config(every: 7)), ValuesOf(Garden, "Garden", Config(every: 4))]);

        // Then
        Assert.Equal("""{"name":"Mercury board check","schedule":"every 4m","prompt":"","script":"mercury-agent-board-check.py","no_agent":true,"deliver":"bot-chat","wrap_response":false}""",
            body.ToJsonString());
    }
}
