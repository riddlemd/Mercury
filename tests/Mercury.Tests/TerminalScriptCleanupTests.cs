using Mercury.Core.Sessions;
using Xunit;

namespace Mercury.Tests;

public sealed class TerminalScriptCleanupTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mercury-term-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    public TerminalScriptCleanupTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    private string Write(string name, TimeSpan age)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, "#!/bin/sh\n");
        File.SetLastWriteTimeUtc(path, Now - age);
        return path;
    }

    [Fact]
    public void Given_an_old_script_When_pruning_Then_it_is_deleted()
    {
        // Given
        var old = Write("hermes-aaa.command", TimeSpan.FromHours(3));
        // When
        var removed = TerminalScriptCleanup.PruneOld(_dir, Now, TimeSpan.FromHours(1));
        // Then
        Assert.False(File.Exists(old));
        Assert.Equal(1, removed);
    }

    [Fact]
    public void Given_a_fresh_script_When_pruning_Then_it_is_kept()
    {
        // Given
        var fresh = Write("hermes-bbb.command", TimeSpan.FromMinutes(1));
        // When
        var removed = TerminalScriptCleanup.PruneOld(_dir, Now, TimeSpan.FromHours(1));
        // Then
        Assert.True(File.Exists(fresh));
        Assert.Equal(0, removed);
    }

    [Fact]
    public void Given_an_old_file_of_another_name_When_pruning_Then_it_is_kept()
    {
        // Given
        var other = Write("notes.txt", TimeSpan.FromDays(9));
        // When
        TerminalScriptCleanup.PruneOld(_dir, Now, TimeSpan.FromHours(1));
        // Then
        Assert.True(File.Exists(other));
    }

    [Fact]
    public void Given_no_folder_When_pruning_Then_nothing_is_deleted_and_nothing_throws()
    {
        // Given
        var missing = Path.Combine(_dir, "absent");
        // When
        var removed = TerminalScriptCleanup.PruneOld(missing, Now, TimeSpan.FromHours(1));
        // Then
        Assert.Equal(0, removed);
    }

    [Fact]
    public void Given_a_script_that_cannot_be_deleted_When_pruning_Then_the_others_still_go()
    {
        // Given
        var stuck = Write("hermes-ccc.command", TimeSpan.FromHours(3));
        var dirLike = Path.Combine(_dir, "hermes-ddd.command");
        Directory.CreateDirectory(dirLike);
        Directory.SetLastWriteTimeUtc(dirLike, Now - TimeSpan.FromHours(3));
        var other = Write("hermes-eee.command", TimeSpan.FromHours(3));
        // When
        var removed = TerminalScriptCleanup.PruneOld(_dir, Now, TimeSpan.FromHours(1));
        // Then
        Assert.False(File.Exists(stuck));
        Assert.False(File.Exists(other));
        Assert.Equal(2, removed);
        Assert.True(Directory.Exists(dirLike));
    }
}
