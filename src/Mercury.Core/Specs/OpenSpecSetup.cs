namespace Mercury.Core.Specs;

/// <summary>
/// What an agent is asked to do to set itself up for OpenSpec. Mercury can't run commands on a machine, the agent can:
/// this is the message that goes in a new chat with it, for the person to read and send. It installs the CLI only when
/// missing, turns telemetry off, sets the project up, and puts the OpenSpec skills in the agent's own skills folder so
/// they load whatever folder a chat starts in (a project's .hermes/skills load only for chats started there, once trusted).
/// </summary>
public static class OpenSpecSetup
{
    /// <summary>The skill every OpenSpec install has; its folder in the agent's skills says the agent has them.</summary>
    public const string MarkerSkill = "openspec-propose";

    /// <summary>The heading of the rules section a group gets for OpenSpec; its presence says the rules have it.</summary>
    public const string RulesHeading = "## Specs (OpenSpec)";

    /// <summary>How a group works from shared specs: short, since every member's rules share one prompt section (RulesBudget).</summary>
    public const string GroupRules = """
        ## Specs (OpenSpec)
        - Plans live in the group repo's `openspec/` folder, on main. Propose a feature that spans members with `openspec-propose` before building it; in `tasks.md`, say which member's tags cover each task.
        - Do only the tasks your tags cover, and tick them in `tasks.md` in the commit that does them. Ask before changing a proposal another member wrote.
        - Whoever proposed a change archives it with `openspec-archive-change` once every task is ticked.
        """;

    /// <summary>The group's rules with the OpenSpec section added at the end (unchanged when it is already there).</summary>
    public static string WithGroupRules(string rules) =>
        rules.Contains(RulesHeading, StringComparison.Ordinal) ? rules : (rules.TrimEnd() + "\n\n" + GroupRules).TrimStart();

    public static string Prompt(string projectFolder, string agentHome, bool windows, bool projectHasOpenSpec)
    {
        var sep = windows ? '\\' : '/';
        var skills = agentHome.TrimEnd('/', '\\') + sep + "skills";
        // The project's own spelling: a folder typed with forward slashes on Windows keeps them.
        var psep = projectFolder.Contains('\\') ? '\\' : projectFolder.Contains('/') ? '/' : sep;
        var install = windows
            ? "In PowerShell: `irm https://openspec.dev/cli/install.ps1 | iex` (it installs to %LOCALAPPDATA%\\Programs\\openspec and adds that to your user PATH; call it by its full path if this shell doesn't see it yet)."
            : "`curl -fsSL https://openspec.dev/cli/install.sh | sh` (it installs to ~/.local/bin; call it by its full path if this shell doesn't see it yet).";
        var init = projectHasOpenSpec
            ? $"The project already has an openspec folder. In `{projectFolder}`, run `openspec update` so its skills match the CLI."
            : $"In `{projectFolder}`, run `openspec init --tools hermes` (project scope). Answer its questions with the defaults.";
        return $"""
            Set yourself up for OpenSpec (spec-driven development) in your project, `{projectFolder}`:

            1. Check for the CLI with `openspec --version`. Only if it isn't installed, install it: {install} Don't use npm or Homebrew unless that fails.
            2. Turn its anonymous usage stats off: `openspec config set telemetry.enabled false`.
            3. {init}
            4. Copy every `openspec-*` skill folder from `{projectFolder.TrimEnd('/', '\\')}{psep}.agents{psep}skills` into your own skills folder, `{skills}`, replacing older copies, so the skills load in every chat whatever folder it starts in.
            5. Don't commit or push anything. Tell me the OpenSpec version, which skills you copied, and which files in the project were added or changed, so I can review them.
            """;
    }
}
