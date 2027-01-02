using Mercury.Core.Gateway;
using Mercury.Core.Gateway.Health;
using Mercury.Core.Groups.Store;
using Mercury.Core.Plugin;

namespace Mercury.Tests;

/// <summary>An install that fails part way never passes for a current one: each file is written until it reads back as the bundled
/// copy (a dropped request is tried again), plugin.yaml goes last, and the check compares every file of a copy that names the
/// bundled version, so a partial or hand-edited copy is outdated and gets rewritten.</summary>
public class PluginInstallSafetyTests
{
    private const string Home = "/u/.hermes";

    private static readonly IReadOnlyList<PluginFile> Package =
        [new("plugin.yaml", "name: mercury\nversion: \"0.2.0\"\n"), new("__init__.py", "VERSION = \"0.2.0\"\n"), new("rules.py", "# rules\n"), new("board.py", "# board\n")];

    // The machine's files, with failures a test can script per write: a thrown error, or a write that lands different text.
    private sealed class FlakyFiles(MemoryMachineFiles inner) : IMachineFiles
    {
        public MemoryMachineFiles Memory => inner;
        public Func<string, int, Exception?>? FailWrite { get; set; }
        public Func<string, string, string>? Land { get; set; }
        public List<string> Attempts { get; } = [];

        public Task<string> HomeAsync(CancellationToken ct = default) => inner.HomeAsync(ct);
        public Task<FileStat?> StatAsync(string path, CancellationToken ct = default) => inner.StatAsync(path, ct);
        public Task<string?> ReadTextAsync(string path, CancellationToken ct = default) => inner.ReadTextAsync(path, ct);
        public Task MkdirAsync(string path, CancellationToken ct = default) => inner.MkdirAsync(path, ct);
        public Task DeleteAsync(string path, bool recursive, CancellationToken ct = default) => inner.DeleteAsync(path, recursive, ct);
        public Task<IReadOnlyList<FileEntry>?> ListAsync(string path, CancellationToken ct = default) => inner.ListAsync(path, ct);

        public Task WriteTextAsync(string path, string content, CancellationToken ct = default)
        {
            Attempts.Add(path);
            var n = Attempts.Count(p => p == path);
            if (FailWrite?.Invoke(path, n) is { } error) throw error;
            return inner.WriteTextAsync(path, Land?.Invoke(path, content) ?? content, ct);
        }
    }

    private sealed class Machine : IPluginMachine
    {
        public FlakyFiles Flaky { get; } = new(new MemoryMachineFiles(Home));
        public IMachineFiles Files => Flaky;
        public List<PluginProfile> Profiles { get; } = [new("default", Home)];
        public Task<IReadOnlyList<PluginProfile>> ProfilesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<PluginProfile>>(Profiles);
        public Task<bool> IsOnAsync(string profile, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> EnableAsync(string profile, CancellationToken ct) => Task.FromResult(false);
        public Task<GatewayFacts> GatewayAsync(CancellationToken ct) => Task.FromResult(new GatewayFacts { Supervision = GatewaySupervision.None });
        public Task RestartAsync(CancellationToken ct) => Task.CompletedTask;

        public void Put(string name, string text) => Flaky.Memory.Put(PluginPaths.File(Home, name), text);
        public string? Read(string name) => Flaky.Memory.Read(PluginPaths.File(Home, name));
    }

    // What RestMachineFiles throws when a request is dropped on the way ("An error occurred while sending the request.").
    private static Exception Dropped() =>
        new MachineFilesException("An error occurred while sending the request.", new HttpRequestException("An error occurred while sending the request.", new IOException("connection reset")));

    private static (MachinePlugin Plugin, List<string> Notes) Plugin(Machine machine)
    {
        var notes = new List<string>();
        var plugin = new MachinePlugin("h1", "Tower", () => machine, "0.2.0", Package) { Delay = (_, _) => Task.CompletedTask, DoneClearAfter = null, WriteRetryDelay = TimeSpan.Zero };
        plugin.Note += notes.Add;
        return (plugin, notes);
    }

    private static async Task UpdateAsync(MachinePlugin plugin)
    {
        await plugin.CheckAsync();
        plugin.RequestInstall();
        await plugin.ConfirmAsync();
    }

    [Fact]
    public async Task Given_a_write_dropped_once_When_the_plugin_is_updated_Then_it_is_tried_again_the_install_completes_and_the_drop_is_logged()
    {
        // Given: an older copy, and a machine that drops the first upload of __init__.py
        var machine = new Machine();
        machine.Put("plugin.yaml", "name: mercury\nversion: \"0.1.0\"\n");
        machine.Flaky.FailWrite = (path, n) => path.EndsWith("__init__.py") && n == 1 ? Dropped() : null;
        var (plugin, notes) = Plugin(machine);

        // When
        await UpdateAsync(plugin);

        // Then
        Assert.Equal(PluginState.Current, plugin.State);
        Assert.Equal(PluginPhase.Done, plugin.Phase);
        Assert.All(Package, f => Assert.Equal(f.Text, machine.Read(f.Name)));
        var note = Assert.Single(notes, n => n.Contains("writing __init__.py failed"));
        Assert.Contains("default", note);
        Assert.Contains("HttpRequestException", note);
        Assert.Contains("connection reset", note);
    }

    [Fact]
    public async Task Given_every_try_of_a_write_dropped_When_the_plugin_is_updated_Then_the_install_fails_naming_the_file_and_the_copy_still_reads_outdated()
    {
        // Given
        var machine = new Machine();
        machine.Put("plugin.yaml", "name: mercury\nversion: \"0.1.0\"\n");
        machine.Flaky.FailWrite = (path, _) => path.EndsWith("__init__.py") ? Dropped() : null;
        var (plugin, _) = Plugin(machine);

        // When
        await UpdateAsync(plugin);

        // Then: three tries, no plugin.yaml of the new version, so this and any older Mercury see it outdated
        Assert.Equal(3, machine.Flaky.Attempts.Count(p => p.EndsWith("__init__.py")));
        Assert.Equal(PluginPhase.Failed, plugin.Phase);
        Assert.Contains("__init__.py", plugin.Error);
        Assert.Equal(PluginState.Outdated, plugin.State);
        Assert.Contains("0.1.0", machine.Read("plugin.yaml"));
    }

    [Fact]
    public async Task Given_a_copy_naming_the_bundled_version_with_a_file_that_differs_When_checked_Then_it_is_outdated_as_incomplete_and_an_update_rewrites_it()
    {
        // Given: what the cut-off update left: the new plugin.yaml, an old __init__.py, a missing board.py
        var machine = new Machine();
        machine.Put("plugin.yaml", Package[0].Text);
        machine.Put("__init__.py", "VERSION = \"0.1.0\"\n");
        machine.Put("rules.py", Package[2].Text);
        var (plugin, notes) = Plugin(machine);

        // When
        await plugin.CheckAsync();

        // Then
        Assert.Equal(PluginState.Outdated, plugin.State);
        Assert.Equal("0.2.0, incomplete", plugin.Installed);
        Assert.Equal("Update Mercury plugin (v0.2.0, incomplete → v0.2.0)", PluginWording.MenuLabel(plugin));
        Assert.Contains(notes, n => n.Contains("__init__.py, board.py"));

        // When it is updated
        plugin.RequestInstall();
        await plugin.ConfirmAsync();

        // Then
        Assert.Equal(PluginState.Current, plugin.State);
        Assert.All(Package, f => Assert.Equal(f.Text, machine.Read(f.Name)));
    }

    [Fact]
    public async Task Given_a_copy_whose_files_came_back_with_windows_line_endings_When_checked_Then_it_is_current()
    {
        // Given: Hermes on Windows saves text files with CRLF
        var machine = new Machine();
        foreach (var f in Package) machine.Put(f.Name, f.Text.Replace("\n", "\r\n"));
        var (plugin, _) = Plugin(machine);

        // When
        await plugin.CheckAsync();

        // Then
        Assert.Equal(PluginState.Current, plugin.State);
    }

    [Fact]
    public async Task Given_one_agent_whole_and_one_incomplete_at_the_bundled_version_When_checked_Then_the_machine_shows_the_incomplete_one()
    {
        // Given: default has the whole package, scribe (listed after it) only the new plugin.yaml
        var machine = new Machine();
        machine.Profiles.Add(new("scribe", Home + "/profiles/scribe"));
        foreach (var f in Package) machine.Put(f.Name, f.Text);
        machine.Flaky.Memory.Put(PluginPaths.File(Home + "/profiles/scribe", "plugin.yaml"), Package[0].Text);
        var (plugin, _) = Plugin(machine);

        // When
        await plugin.CheckAsync();

        // Then
        Assert.Equal(PluginState.Outdated, plugin.State);
        Assert.Equal("0.2.0, incomplete", plugin.Installed);
        Assert.Equal(["scribe: update v0.2.0, incomplete → v0.2.0"], PluginWording.PlanLines(plugin));
    }

    [Fact]
    public async Task Given_an_older_copy_When_checked_Then_only_its_plugin_yaml_is_read()
    {
        // Given
        var machine = new Machine();
        machine.Put("plugin.yaml", "name: mercury\nversion: \"0.1.0\"\n");
        var reads = new List<string>();
        machine.Flaky.Memory.AfterRead += reads.Add;
        var (plugin, _) = Plugin(machine);

        // When
        await plugin.CheckAsync();

        // Then
        Assert.Equal(PluginState.Outdated, plugin.State);
        Assert.Equal([PluginPaths.File(Home, "plugin.yaml")], reads);
    }

    [Fact]
    public async Task Given_an_update_When_its_files_are_written_Then_plugin_yaml_is_written_last()
    {
        // Given
        var machine = new Machine();
        machine.Put("plugin.yaml", "name: mercury\nversion: \"0.1.0\"\n");
        var (plugin, _) = Plugin(machine);

        // When
        await UpdateAsync(plugin);

        // Then
        Assert.Equal(PluginPaths.File(Home, "plugin.yaml"), machine.Flaky.Attempts[^1]);
        Assert.Equal(Package.Count, machine.Flaky.Attempts.Count);
    }

    [Fact]
    public async Task Given_a_write_that_lands_different_text_When_the_plugin_is_updated_Then_the_read_back_catches_it_and_the_install_fails()
    {
        // Given: the machine accepts rules.py but keeps a cut copy
        var machine = new Machine();
        machine.Put("plugin.yaml", "name: mercury\nversion: \"0.1.0\"\n");
        machine.Flaky.Land = (path, text) => path.EndsWith("rules.py") ? text[..3] : text;
        var (plugin, notes) = Plugin(machine);

        // When
        await UpdateAsync(plugin);

        // Then
        Assert.Equal(3, machine.Flaky.Attempts.Count(p => p.EndsWith("rules.py")));
        Assert.Equal(PluginPhase.Failed, plugin.Phase);
        Assert.Contains(notes, n => n.Contains("rules.py") && n.Contains("differs from the bundled copy"));
        Assert.Equal(PluginState.Outdated, plugin.State);
    }

    [Fact]
    public async Task Given_a_write_the_machine_refuses_with_a_reason_When_the_plugin_is_updated_Then_it_is_not_tried_again()
    {
        // Given: a refusal that will be the same every time (Hermes won't write the path)
        var machine = new Machine();
        machine.Put("plugin.yaml", "name: mercury\nversion: \"0.1.0\"\n");
        machine.Flaky.FailWrite = (path, _) => path.EndsWith("__init__.py")
            ? new MachineFilesException("path_forbidden", new GatewayRpcException("POST /api/fs/write-text", 403, "path_forbidden")) : null;
        var (plugin, _) = Plugin(machine);

        // When
        await UpdateAsync(plugin);

        // Then
        Assert.Single(machine.Flaky.Attempts, p => p.EndsWith("__init__.py"));
        Assert.Equal(PluginPhase.Failed, plugin.Phase);
    }

    [Fact]
    public async Task Given_the_person_cancels_during_a_write_When_the_plugin_is_updated_Then_the_write_is_not_tried_again()
    {
        // Given
        var machine = new Machine();
        machine.Put("plugin.yaml", "name: mercury\nversion: \"0.1.0\"\n");
        using var cancel = new CancellationTokenSource();
        machine.Flaky.FailWrite = (path, _) =>
        {
            if (!path.EndsWith("__init__.py")) return null;
            cancel.Cancel();
            return new OperationCanceledException(cancel.Token);
        };
        var (plugin, _) = Plugin(machine);
        await plugin.CheckAsync();
        plugin.RequestInstall();

        // When
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plugin.ConfirmAsync(cancel.Token));

        // Then
        Assert.Single(machine.Flaky.Attempts, p => p.EndsWith("__init__.py"));
        Assert.Contains("0.1.0", machine.Read("plugin.yaml"));
    }

    public static TheoryData<string, Exception, bool> Failures => new()
    {
        { "dropped request", Dropped(), true },
        { "timeout", new MachineFilesException("the machine didn't answer in time", new TaskCanceledException()), true },
        { "gateway gone", new GatewayDisconnectedException("closed"), true },
        { "server error", new MachineFilesException("bad gateway", new GatewayRpcException("POST /api/fs/write-text", 502, "bad_gateway")), true },
        { "no status", new GatewayRpcException("POST /api/fs/write-text", null, "http_error"), true },
        { "gateway timeout reason", new GatewayRpcException("POST /api/fs/write-text", 400, "request_timeout"), true },
        { "refused path", new MachineFilesException("path_forbidden", new GatewayRpcException("POST /api/fs/write-text", 403, "path_forbidden")), false },
        { "plain refusal", new MachineFilesException("too large to read whole"), false },
        { "a bug", new InvalidOperationException("boom"), false },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void Given_a_write_failure_When_classified_Then_only_transport_timeout_and_server_errors_are_tried_again(string what, Exception error, bool transient)
    {
        // When / Then
        Assert.True(PluginFiles.Transient(error) == transient, what);
    }

    [Theory]
    [InlineData("a\nb\n", "a\r\nb\r\n", true)]
    [InlineData("a\nb\n", "a\nb", false)]
    [InlineData("a\n", null, false)]
    public void Given_two_texts_When_compared_Then_only_line_endings_are_ignored(string bundled, string? installed, bool same)
    {
        // When / Then
        Assert.Equal(same, PluginFiles.Same(bundled, installed));
    }

    [Fact]
    public void Given_the_bundled_package_When_ordered_for_writing_Then_plugin_yaml_is_last_and_the_rest_keep_their_order()
    {
        // When
        var order = PluginFiles.InWriteOrder(Package).Select(f => f.Name).ToList();

        // Then
        Assert.Equal(["__init__.py", "rules.py", "board.py", "plugin.yaml"], order);
    }
}
