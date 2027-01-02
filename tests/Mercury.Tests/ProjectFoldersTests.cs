using Mercury.Core.Agents;
using Mercury.Core.Groups.Store;

namespace Mercury.Tests;

public class ProjectFoldersTests
{
    [Fact]
    public async Task Given_a_plain_repository_When_a_subfolder_is_picked_Then_the_folder_above_git_is_the_project()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        files.Put("/p/Deceit/.git/HEAD", "ref: refs/heads/main\n");
        files.Put("/p/Deceit/Source/Game/a.cpp", "");

        // When
        var result = await ProjectFolders.ResolveAsync(files, "/p/Deceit/Source/Game");

        // Then
        Assert.Equal(("/p/Deceit", "main", null, null), (result.Folder, result.Branch, result.Problem, result.Note));
    }

    [Fact]
    public async Task Given_a_plain_repository_on_a_feature_branch_When_picked_Then_it_is_kept_with_a_note_about_the_branch()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        files.Put("/p/Mamn/.git/HEAD", "ref: refs/heads/combat\n");

        // When
        var result = await ProjectFolders.ResolveAsync(files, "/p/Mamn/");

        // Then
        Assert.Equal("/p/Mamn", result.Folder);
        Assert.Contains("combat", result.Note);
    }

    [Fact]
    public async Task Given_worktrees_When_a_linked_worktree_is_picked_Then_the_one_on_main_is_the_project()
    {
        // Given: Mercury's layout on Windows, the main checkout holding .git and a linked worktree beside it
        var files = new MemoryMachineFiles("C:\\Users\\me");
        files.Put("C:\\r\\Mercury\\main\\.git\\HEAD", "ref: refs/heads/main\n");
        files.Put("C:\\r\\Mercury\\main\\.git\\worktrees\\fix-windows\\HEAD", "ref: refs/heads/fix/windows\n");
        files.Put("C:\\r\\Mercury\\main\\.git\\worktrees\\fix-windows\\gitdir", "C:/r/Mercury/fix-windows/.git\n");
        files.Put("C:\\r\\Mercury\\main\\.git\\worktrees\\fix-windows\\commondir", "../..\n");
        files.Put("C:\\r\\Mercury\\fix-windows\\.git", "gitdir: C:/r/Mercury/main/.git/worktrees/fix-windows\n");
        files.Put("C:\\r\\Mercury\\fix-windows\\src\\x.cs", "");

        // When
        var fromLinked = await ProjectFolders.ResolveAsync(files, "C:\\r\\Mercury\\fix-windows\\src");
        var fromMain = await ProjectFolders.ResolveAsync(files, "C:\\r\\Mercury\\main");

        // Then
        Assert.Equal(("C:\\r\\Mercury\\main", "main"), (fromLinked.Folder, fromLinked.Branch));
        Assert.Equal(("C:\\r\\Mercury\\main", "main"), (fromMain.Folder, fromMain.Branch));
    }

    [Fact]
    public async Task Given_worktrees_where_main_is_a_linked_one_When_picked_Then_that_worktree_is_the_project()
    {
        // Given: the first checkout has moved to a feature branch; main lives in a worktree
        var files = new MemoryMachineFiles("/h");
        files.Put("/r/app/.git/HEAD", "ref: refs/heads/feature\n");
        files.Put("/r/app/.git/worktrees/trunk/HEAD", "ref: refs/heads/master\n");
        files.Put("/r/app/.git/worktrees/trunk/gitdir", "/r/app-trunk/.git\n");
        files.Put("/r/app-trunk/.git", "gitdir: /r/app/.git/worktrees/trunk\n");

        // When
        var result = await ProjectFolders.ResolveAsync(files, "/r/app");

        // Then
        Assert.Equal(("/r/app-trunk", "master"), (result.Folder, result.Branch));
    }

    [Fact]
    public async Task Given_a_bare_repository_with_worktrees_When_one_is_picked_Then_the_main_worktree_is_the_project()
    {
        // Given: .bare holds the repository, every checkout is a worktree
        var files = new MemoryMachineFiles("/h");
        files.Put("/r/k/.bare/HEAD", "ref: refs/heads/main\n");
        files.Put("/r/k/.bare/worktrees/main/HEAD", "ref: refs/heads/main\n");
        files.Put("/r/k/.bare/worktrees/main/gitdir", "/r/k/main/.git\n");
        files.Put("/r/k/.bare/worktrees/dev/HEAD", "ref: refs/heads/dev\n");
        files.Put("/r/k/.bare/worktrees/dev/gitdir", "/r/k/dev/.git\n");
        files.Put("/r/k/main/.git", "gitdir: /r/k/.bare/worktrees/main\n");
        files.Put("/r/k/dev/.git", "gitdir: ../.bare/worktrees/dev\n");

        // When
        var result = await ProjectFolders.ResolveAsync(files, "/r/k/dev");

        // Then
        Assert.Equal(("/r/k/main", "main"), (result.Folder, result.Branch));
    }

    [Fact]
    public async Task Given_only_worktrees_hermes_made_When_the_main_checkout_is_on_a_feature_branch_Then_it_is_still_the_project()
    {
        // Given: Hermes made <repo>/.worktrees/fix-login for a chat; the main checkout itself is on a feature branch
        var files = new MemoryMachineFiles("/h");
        files.Put("/r/game/.git/HEAD", "ref: refs/heads/combat\n");
        files.Put("/r/game/.git/worktrees/fix-login/HEAD", "ref: refs/heads/hermes/fix-login\n");
        files.Put("/r/game/.git/worktrees/fix-login/gitdir", "/r/game/.worktrees/fix-login/.git\n");
        files.Put("/r/game/.worktrees/fix-login/.git", "gitdir: /r/game/.git/worktrees/fix-login\n");

        // When
        var fromMain = await ProjectFolders.ResolveAsync(files, "/r/game");
        var fromScratch = await ProjectFolders.ResolveAsync(files, "/r/game/.worktrees/fix-login");

        // Then
        Assert.Equal(("/r/game", "combat"), (fromMain.Folder, fromMain.Branch));
        Assert.Contains("combat", fromMain.Note);
        Assert.Equal("/r/game", fromScratch.Folder);
    }

    [Fact]
    public async Task Given_worktrees_none_on_main_When_picked_Then_there_is_nowhere_to_read_specs_from()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        files.Put("/r/a/.git/HEAD", "ref: refs/heads/one\n");
        files.Put("/r/a/.git/worktrees/b/HEAD", "ref: refs/heads/two\n");
        files.Put("/r/a/.git/worktrees/b/gitdir", "/r/b/.git\n");
        files.Put("/r/b/.git", "gitdir: /r/a/.git/worktrees/b\n");

        // When
        var result = await ProjectFolders.ResolveAsync(files, "/r/b");

        // Then
        Assert.Null(result.Folder);
        Assert.Contains("main or master", result.Problem);
    }

    [Fact]
    public async Task Given_a_folder_outside_git_or_missing_When_picked_Then_it_is_kept_with_a_note_or_refused()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        files.Put("/notes/a.md", "");

        // When
        var plain = await ProjectFolders.ResolveAsync(files, "/notes");
        var missing = await ProjectFolders.ResolveAsync(files, "/nowhere");

        // Then
        Assert.Equal("/notes", plain.Folder);
        Assert.NotNull(plain.Note);
        Assert.Null(missing.Folder);
        Assert.NotNull(missing.Problem);
    }
}
