using Mercury.Core.Groups.Store;
using Mercury.Core.Specs;

namespace Mercury.Tests;

public class OpenSpecReaderTests
{
    private static MemoryMachineFiles Project()
    {
        var files = new MemoryMachineFiles("/h");
        files.Put("/p/game/openspec/config.yaml", "schema: spec-driven\n");
        files.Put("/p/game/openspec/changes/add-lobby/proposal.md", "# Proposal: Add a lobby\n\n## Why\nPlayers wait alone before a round.\nA lobby lets them gather.\n\n## What Changes\n- lobby\n");
        files.Put("/p/game/openspec/changes/add-lobby/tasks.md", "## 1. Server\n- [x] 1.1 Room list\n- [X] 1.2 Join\n- [ ] 1.3 Leave\n\n## 2. UI\n  - [ ] 2.1 Screen\n");
        files.Put("/p/game/openspec/changes/add-lobby/design.md", "# Design\n");
        files.Put("/p/game/openspec/changes/add-lobby/specs/matchmaking/spec.md", "## ADDED Requirements\n");
        files.Put("/p/game/openspec/changes/fix-spawn/tasks.md", "- [x] one\n");
        files.Put("/p/game/openspec/specs/matchmaking/spec.md", "# matchmaking\n\n## Purpose\nHow players find a round.\n\n## Requirements\n### Requirement: Queue\nx\n### Requirement: Cancel\ny\n");
        files.Put("/p/game/openspec/changes/archive/2026-12-01-add-chat/proposal.md", "# Add chat\n");
        files.Put("/p/game/openspec/changes/archive/2026-12-20-add-voice/proposal.md", "# Add voice\n");
        return files;
    }

    [Fact]
    public async Task Given_a_project_with_openspec_When_read_Then_changes_specs_and_archive_come_from_its_files()
    {
        // When
        var snap = await OpenSpecReader.ReadAsync(Project(), "/p/game");

        // Then
        Assert.False(snap.Missing);
        Assert.Null(snap.Problem);
        var lobby = snap.Changes[0];
        Assert.Equal(("add-lobby", "Add a lobby", "Players wait alone before a round. A lobby lets them gather."), (lobby.Name, lobby.Title, lobby.Why));
        Assert.Equal((2, 4, true), (lobby.TasksDone, lobby.TasksTotal, lobby.HasDesign));
        Assert.Equal(["matchmaking"], lobby.Capabilities);
        var spawn = snap.Changes[1];
        Assert.Equal(("Fix spawn", true), (spawn.Title, spawn.Finished));
        var spec = Assert.Single(snap.Specs);
        Assert.Equal(("matchmaking", "How players find a round.", 2), (spec.Name, spec.Purpose, spec.Requirements));
        Assert.Equal(["add-voice", "add-chat"], snap.Archived.Select(a => a.Name));
        Assert.Equal("2026-12-20", snap.Archived[0].Date);
    }

    [Fact]
    public async Task Given_a_project_without_openspec_When_read_Then_it_is_not_set_up()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        files.Put("/p/plain/README.md", "");

        // When
        var snap = await OpenSpecReader.ReadAsync(files, "/p/plain");

        // Then
        Assert.True(snap.Missing);
        Assert.Empty(snap.Changes);
    }

    [Fact]
    public async Task Given_a_machine_that_refuses_When_read_Then_the_problem_is_said()
    {
        // Given
        var files = Project();
        files.Fail = (op, path) => path.EndsWith("specs", StringComparison.Ordinal) ? "the machine said no" : null;

        // When
        var snap = await OpenSpecReader.ReadAsync(files, "/p/game");

        // Then
        Assert.Contains("the machine said no", snap.Problem);
    }

    [Theory]
    [InlineData("# Proposal\n\n## Why", null)]
    [InlineData("# Change Proposal", null)]
    [InlineData("# Proposal: Add presets", "Add presets")]
    [InlineData("## Why\nno title", null)]
    [InlineData("# Separate `--yes` from the gate", "Separate `--yes` from the gate")]
    public void Given_a_proposal_When_its_title_is_read_Then_a_bare_proposal_heading_is_no_title(string text, string? expected)
    {
        // When / Then
        Assert.Equal(expected, OpenSpecReader.Heading(text));
    }

    [Theory]
    [InlineData(null, 0, 0)]
    [InlineData("- [ ] a\n* [x] b\n  - [X] c\nnot - [x] inline", 2, 3)]
    public void Given_a_tasks_list_When_counted_Then_only_list_checkboxes_count(string? text, int done, int total)
    {
        // When / Then
        Assert.Equal((done, total), OpenSpecReader.Tasks(text));
    }

    [Fact]
    public async Task Given_a_windows_project_When_read_Then_its_paths_use_backslashes()
    {
        // Given
        var files = new MemoryMachineFiles("C:\\Users\\me");
        files.Put("D:\\Projects\\Deceit\\openspec\\changes\\add-roles\\tasks.md", "- [ ] one\n");

        // When
        var snap = await OpenSpecReader.ReadAsync(files, "D:\\Projects\\Deceit");

        // Then
        Assert.Equal("D:\\Projects\\Deceit\\openspec", snap.Root);
        Assert.Equal(("add-roles", 0, 1), (snap.Changes[0].Name, snap.Changes[0].TasksDone, snap.Changes[0].TasksTotal));
    }

    [Fact]
    public void Given_group_rules_When_the_openspec_section_is_added_Then_it_goes_once_at_the_end_and_stays_short()
    {
        // When
        var once = OpenSpecSetup.WithGroupRules("# Rules\n\n- be kind\n");
        var twice = OpenSpecSetup.WithGroupRules(once);

        // Then
        Assert.Equal(once, twice);
        Assert.StartsWith("# Rules", once);
        Assert.EndsWith(OpenSpecSetup.GroupRules, once);
        Assert.True(OpenSpecSetup.GroupRules.Length < 700, $"{OpenSpecSetup.GroupRules.Length} characters");
    }

    [Fact]
    public void Given_a_project_When_the_setup_prompt_is_written_Then_it_names_the_project_the_skills_folder_and_the_installer_for_its_machine()
    {
        // When
        var windows = OpenSpecSetup.Prompt("D:\\Projects\\Deceit", "C:\\Users\\me\\AppData\\Local\\hermes\\profiles\\deceit-game", windows: true, projectHasOpenSpec: false);
        var mac = OpenSpecSetup.Prompt("/Users/me/dev/app", "/Users/me/.hermes/profiles/app", windows: false, projectHasOpenSpec: true);

        // Then
        Assert.Contains("install.ps1", windows);
        Assert.Contains("openspec init --tools hermes", windows);
        Assert.Contains("D:\\Projects\\Deceit\\.agents\\skills", windows);
        Assert.Contains("C:\\Users\\me\\AppData\\Local\\hermes\\profiles\\deceit-game\\skills", windows);
        Assert.Contains("install.sh", mac);
        Assert.Contains("openspec update", mac);
        Assert.Contains("telemetry.enabled false", mac);
        Assert.Contains("Don't commit or push", mac);
    }
}
