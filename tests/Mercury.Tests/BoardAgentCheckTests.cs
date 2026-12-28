using System.Text.Json.Nodes;
using Mercury.Core.Groups.Board;

namespace Mercury.Tests;

/// <summary>One board-check job per agent, covering every group the agent is in.</summary>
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
        // Given: no token for Garden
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
    public async Task Given_the_last_group_removed_When_applied_Then_the_job_and_script_go()
    {
        // Given: set up
        var world = new World();
        var boards = new[] { ValuesOf(Studio, "Studio") };
        var setup = await BoardWatch.PlanSetupAsync(GroupOf(Studio, "Studio"), [Ada(boards)], AdaToken, world.Client);
        await BoardWatch.ApplyAsync(setup, GroupOf(Studio, "Studio"), AdaToken, world.Client);

        // When
        var plan = await BoardWatch.PlanRemovalAsync(GroupOf(Studio, "Studio"), [Ada(boards)], world.Client);
        await BoardWatch.ApplyAsync(plan, GroupOf(Studio, "Studio"), new Dictionary<string, string>(), world.Client);

        // Then
        Assert.Empty(world.Studio.Jobs("ada"));
        Assert.DoesNotContain(world.Studio.Files.Keys, k => k.Contains("board", StringComparison.Ordinal) && k.Contains("scripts/", StringComparison.Ordinal));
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
        var boards = new[] { ValuesOf(Studio, "Studio"), ValuesOf(Garden, "Garden") };

        // When
        var status = await BoardWatch.StatusAsync(GroupOf(Studio, "Studio"), [Ada(boards)], world.Client);

        // Then
        Assert.False(status[0].TokenSet);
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
