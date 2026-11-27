namespace SquadDash.Tests;

[TestFixture]
internal sealed class SessionWorkspaceTests {
    [Test]
    public void Create_NoSolutionFiles_ReturnNullSolutionPathAndName() {
        using var workspace = new TestWorkspace();

        var result = SessionWorkspace.Create(workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(result.FolderPath, Is.EqualTo(workspace.RootPath.TrimEnd(Path.DirectorySeparatorChar)));
            Assert.That(result.SolutionPath, Is.Null);
            Assert.That(result.SolutionName, Is.Null);
        });
    }

    [Test]
    public void Create_SingleSlnFile_SetsPathAndName() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile("MyApp.sln", "");

        var result = SessionWorkspace.Create(workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(result.SolutionPath, Is.EqualTo(workspace.GetPath("MyApp.sln")));
            Assert.That(result.SolutionName, Is.EqualTo("MyApp.sln"));
        });
    }

    [Test]
    public void Create_SingleSlnxFile_SetsPathAndName() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile("MyApp.slnx", "");

        var result = SessionWorkspace.Create(workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(result.SolutionPath, Is.EqualTo(workspace.GetPath("MyApp.slnx")));
            Assert.That(result.SolutionName, Is.EqualTo("MyApp.slnx"));
        });
    }

    [Test]
    public void Create_BothSlnAndSlnx_PrefersSlnOverSlnx() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile("MyApp.slnx", "");
        workspace.CreateFile("MyApp.sln", "");

        var result = SessionWorkspace.Create(workspace.RootPath);

        Assert.That(result.SolutionName, Is.EqualTo("MyApp.sln"));
    }

    [Test]
    public void Create_MultipleSlnFiles_PicksAlphabeticallyFirst() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile("zeta.sln", "");
        workspace.CreateFile("alpha.sln", "");
        workspace.CreateFile("middle.sln", "");

        var result = SessionWorkspace.Create(workspace.RootPath);

        Assert.That(result.SolutionName, Is.EqualTo("alpha.sln"));
    }

    [Test]
    public void Create_TrailingSlashInInput_NormalizesPath() {
        using var workspace = new TestWorkspace();
        var pathWithSlash = workspace.RootPath + Path.DirectorySeparatorChar;

        var result = SessionWorkspace.Create(pathWithSlash);

        Assert.That(result.FolderPath, Does.Not.EndWith(Path.DirectorySeparatorChar.ToString()));
    }

    [Test]
    public void SquadFolderPath_ReturnsSquadSubdirectory() {
        using var workspace = new TestWorkspace();

        var result = SessionWorkspace.Create(workspace.RootPath);

        Assert.That(result.SquadFolderPath, Is.EqualTo(Path.Combine(result.FolderPath, ".squad")));
    }

    [Test]
    public void Create_SlnInSubdirectory_IsNotDetected() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(Path.Combine("subdir", "Hidden.sln"), "");

        var result = SessionWorkspace.Create(workspace.RootPath);

        Assert.That(result.SolutionPath, Is.Null);
    }

    [TestCase(".squad", false)]
    [TestCase(".ai-team", false)]
    [TestCase(".squad", true)]
    [TestCase(".ai-team", true)]
    public void SquadFolderPath_GitWorktree_PreservesMainAndLinkedDiscovery(string directoryName, bool linked) {
        using var workspace = new TestWorkspace();
        Directory.CreateDirectory(workspace.GetPath("main", ".git", "worktrees", "feature"));
        workspace.CreateFile("feature\\.git", "gitdir: ..\\main\\.git\\worktrees\\feature\n");
        workspace.CreateFile(Path.Combine("main", directoryName, "team.md"), "# Main team");
        if (linked) {
            workspace.CreateFile(Path.Combine("main", directoryName, "config.json"),
                """{"version":1,"teamRoot":"..\\linked"}""");
            workspace.CreateFile(Path.Combine("linked", directoryName, "team.md"), "# Linked team");
        }

        var session = SessionWorkspace.Create(workspace.GetPath("feature"));
        var expected = linked ? workspace.GetPath("linked", directoryName) : workspace.GetPath("main", directoryName);

        Assert.Multiple(() => {
            Assert.That(session.SquadFolderPath, Is.EqualTo(expected));
            Assert.That(session.ProjectSquadFolderPath, Is.EqualTo(workspace.GetPath("main", directoryName)));
            Assert.That(Directory.Exists(workspace.GetPath("feature", ".squad")), Is.False);
            Assert.That(SquadWorkspaceLayoutResolver.ResolveTeamFilePath(session.FolderPath, "team.md"),
                Is.EqualTo(Path.Combine(expected, "team.md")));
        });
    }

    [Test]
    public void SquadFolderPath_WorktreeLocalState_TakesPrecedenceOverMainCheckout() {
        using var workspace = new TestWorkspace();
        Directory.CreateDirectory(workspace.GetPath("main", ".git", "worktrees", "feature"));
        workspace.CreateFile("main\\.squad\\team.md", "# Main team");
        workspace.CreateFile("feature\\.git", "gitdir: ..\\main\\.git\\worktrees\\feature\n");
        workspace.CreateFile("feature\\.squad\\config.json", """{"version":1}""");
        workspace.CreateFile("feature\\.squad\\team.md", "# Feature team");

        var session = SessionWorkspace.Create(workspace.GetPath("feature"));

        Assert.That(session.SquadFolderPath, Is.EqualTo(workspace.GetPath("feature", ".squad")));
    }

    [Test]
    public void SquadFolderPath_StopsDiscoveryAtGitRepositoryBoundary() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\team.md", "# Unrelated parent team");
        Directory.CreateDirectory(workspace.GetPath("nested", ".git"));

        var session = SessionWorkspace.Create(workspace.GetPath("nested"));

        Assert.That(session.SquadFolderPath, Is.EqualTo(workspace.GetPath("nested", ".squad")));
        Assert.That(SquadWorkspaceLayoutResolver.Resolve(session.FolderPath), Is.Null);
    }
}
