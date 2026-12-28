using Mercury.Core.Plugin;

namespace Mercury.Tests;

public class PluginReadyMemoryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mercury-ready-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private string File_ => Path.Combine(_dir, "plugin-ready.json");

    [Fact]
    public void Given_a_machine_marked_ready_for_this_version_When_read_by_a_new_store_Then_it_was_ready()
    {
        // Given
        new PluginReadyMemory(File_).Mark("h1", "0.5.1");

        // When
        var ready = new PluginReadyMemory(File_).WasReady("h1", "0.5.1");

        // Then
        Assert.True(ready);
    }

    [Fact]
    public void Given_a_machine_marked_ready_for_an_older_version_When_asked_about_the_new_one_Then_it_was_not_ready()
    {
        // Given
        var memory = new PluginReadyMemory(File_);
        memory.Mark("h1", "0.5.0");

        // When
        var ready = memory.WasReady("h1", "0.5.1");

        // Then
        Assert.False(ready);
    }

    [Fact]
    public void Given_a_ready_machine_When_forgotten_Then_it_is_no_longer_ready_after_a_restart()
    {
        // Given
        new PluginReadyMemory(File_).Mark("h1", "0.5.1");

        // When
        new PluginReadyMemory(File_).Clear("h1");

        // Then
        Assert.False(new PluginReadyMemory(File_).WasReady("h1", "0.5.1"));
    }

    [Fact]
    public void Given_no_file_or_a_broken_one_When_asked_Then_no_machine_was_ready()
    {
        // Given
        Directory.CreateDirectory(_dir);
        File.WriteAllText(File_, "{ not json");

        // When / Then
        Assert.False(new PluginReadyMemory(File_).WasReady("h1", "0.5.1"));
        Assert.False(new PluginReadyMemory(Path.Combine(_dir, "missing.json")).WasReady("h1", "0.5.1"));
    }

    [Fact]
    public void Given_no_path_When_marked_Then_it_lasts_for_the_session_only()
    {
        // Given
        var memory = new PluginReadyMemory(null);

        // When
        memory.Mark("h1", "0.5.1");

        // Then
        Assert.True(memory.WasReady("h1", "0.5.1"));
        Assert.False(Directory.Exists(_dir));
    }
}
