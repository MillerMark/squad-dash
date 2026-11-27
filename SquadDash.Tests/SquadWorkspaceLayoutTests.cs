using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture, NonParallelizable]
internal sealed class SquadWorkspaceLayoutTests {
    [TestCase("""{"version":1}""")]
    [TestCase("""{"version":1,"teamRoot":".squad"}""")]
    [TestCase("""{"version":1,"teamRoot":".","stateBackend":"local","projectKey":"example"}""")]
    public void Resolve_UninitializedLocalState_IsResolvedWithoutWriting(string config) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\config.json", config);
        var roots = new Dictionary<string, string> { ["workspace"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);

        var layout = SquadWorkspaceLayoutResolver.Resolve(workspace.RootPath)!;
        var safety = SquadWorkspaceMutationSafety.Observe(workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(layout.Config.Status, Is.EqualTo(SquadWorkspaceConfigStatus.Valid));
            Assert.That(layout.Config.SchemaVersion, Is.EqualTo("1"));
            Assert.That(layout.TeamSquadFolderPath, Is.EqualTo(workspace.GetPath(".squad")));
            Assert.That(layout.IsRemote, Is.False);
            Assert.That(layout.IsTeamStateResolved, Is.True);
            Assert.That(layout.RequiresReadOnly, Is.False);
            Assert.That(safety.ProtectCasting, Is.False);
            Assert.That(File.Exists(layout.TeamFilePath), Is.False);
            Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Resolve_UnavailableLinkedState_RemainsProtectedWithoutLocalInitialization(bool linkedDirectoryExists) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\config.json", """{"version":1,"teamRoot":"linked"}""");
        if (linkedDirectoryExists)
            Directory.CreateDirectory(workspace.GetPath("linked", ".squad"));
        var roots = new Dictionary<string, string> { ["workspace"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);

        var layout = SquadWorkspaceLayoutResolver.Resolve(workspace.RootPath)!;
        var safety = SquadWorkspaceMutationSafety.Observe(workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(layout.TeamSquadFolderPath, Is.Not.EqualTo(workspace.GetPath(".squad")));
            Assert.That(layout.IsRemote, Is.True);
            Assert.That(layout.IsTeamStateResolved, Is.False);
            Assert.That(layout.RequiresReadOnly, Is.True);
            Assert.That(safety.ProtectCasting, Is.True);
            Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
        });
    }

    [TestCase("""{"version":1}""")]
    [TestCase("""{"version":1,"stateBackend":"local"}""")]
    [TestCase("""{"version":1,"teamRoot":".","stateBackend":"local"}""")]
    [TestCase("""{"version":1,"teamRoot":".squad","projectKey":"example"}""")]
    public void Resolve_OptionalTeamRoot_PreservesLocalDiscovery(string config) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\config.json", config);
        workspace.CreateFile(".squad\\team.md", "# Team");

        var layout = SquadWorkspaceLayoutResolver.Resolve(workspace.RootPath)!;

        Assert.Multiple(() => {
            Assert.That(layout.Config.Status, Is.EqualTo(SquadWorkspaceConfigStatus.Valid));
            Assert.That(layout.Config.SchemaVersion, Is.EqualTo("1"));
            Assert.That(layout.TeamSquadFolderPath, Is.EqualTo(workspace.GetPath(".squad")));
            Assert.That(layout.IsRemote, Is.False);
            Assert.That(layout.IsTeamStateResolved, Is.True);
            Assert.That(layout.RequiresReadOnly, Is.False);
            Assert.That(SquadWorkspaceMutationSafety.Observe(workspace.RootPath).ProtectCasting, Is.False);
            Assert.That(File.ReadAllText(layout.ProjectConfigPath), Is.EqualTo(config));
        });
    }

    [TestCase("{}", "version")]
    [TestCase("""{"version":null}""", "version")]
    [TestCase("""{"version":"1"}""", "version")]
    [TestCase("""{"version":true}""", "version")]
    [TestCase("""{"version":{}}""", "version")]
    [TestCase("""{"version":1,"teamRoot":null}""", "teamRoot")]
    [TestCase("""{"version":1,"teamRoot":""}""", "teamRoot")]
    [TestCase("""{"version":1,"teamRoot":7}""", "teamRoot")]
    [TestCase("""{"version":1,"stateBackend":false}""", "stateBackend")]
    [TestCase("""{"version":1,"stateLocation":[]}""", "stateLocation")]
    [TestCase("""{"version":1,"projectKey":{}}""", "projectKey")]
    [TestCase("""{"version":1,"version":2}""", "duplicated")]
    public void Resolve_InvalidUsedFields_AreDiagnosed(string config, string diagnostic) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\config.json", config);
        workspace.CreateFile(".squad\\team.md", "# Inspectable");

        var layout = SquadWorkspaceLayoutResolver.Resolve(workspace.RootPath)!;

        Assert.Multiple(() => {
            Assert.That(layout.Config.Status, Is.EqualTo(SquadWorkspaceConfigStatus.Invalid));
            Assert.That(layout.Config.Diagnostic, Does.Contain(diagnostic));
            Assert.That(layout.IsTeamStateResolved, Is.False);
            Assert.That(layout.RequiresReadOnly, Is.True);
            Assert.That(File.Exists(layout.TeamFilePath), Is.True);
            Assert.That(File.ReadAllText(layout.ProjectConfigPath), Is.EqualTo(config));
        });
    }

    [Test]
    public void Resolve_FieldsAreReadIndependently_EvenWhenAnotherFieldIsInvalid() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\config.json",
            """{"version":"wrong","teamRoot":false,"stateBackend":"future-store","stateLocation":"external","projectKey":"example","future":{"x":1}}""");

        var layout = SquadWorkspaceLayoutResolver.Resolve(workspace.RootPath)!;

        Assert.Multiple(() => {
            Assert.That(layout.Config.Status, Is.EqualTo(SquadWorkspaceConfigStatus.Invalid));
            Assert.That(layout.Config.TeamRoot, Is.Null);
            Assert.That(layout.StateBackend, Is.EqualTo("future-store"));
            Assert.That(layout.StateLocation, Is.EqualTo("external"));
            Assert.That(layout.ProjectKey, Is.EqualTo("example"));
            Assert.That(layout.Config.HasUnknownProperties, Is.True);
            Assert.That(layout.IsTeamStateResolved, Is.False);
            Assert.That(layout.RequiresReadOnly, Is.True);
        });
    }

    [TestCase("1", false)]
    [TestCase("2", true)]
    [TestCase("1.5", true)]
    [TestCase("999", true)]
    public void Resolve_NumericSchema_IsNotCliVersionEvidence(string version, bool readOnly) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\config.json", $$"""{"version":{{version}}}""");

        var layout = SquadWorkspaceLayoutResolver.Resolve(workspace.RootPath)!;

        Assert.Multiple(() => {
            Assert.That(layout.Config.Status, Is.EqualTo(SquadWorkspaceConfigStatus.Valid));
            Assert.That(layout.Config.SchemaVersion, Is.EqualTo(version));
            Assert.That(layout.RequiresReadOnly, Is.EqualTo(readOnly));
            Assert.That(SquadWorkspaceMutationSafety.Observe(workspace.RootPath).ProtectCasting, Is.EqualTo(readOnly));
        });
    }

    [Test]
    public void Resolve_UnknownProperties_ArePreservedWithoutRejectingKnownFields() {
        using var workspace = new TestWorkspace();
        const string config = """{"version":1,"stateBackend":"local","future":{"preserve":[1,2]},"other":null}""";
        workspace.CreateFile(".squad\\config.json", config);
        var path = workspace.GetPath(".squad", "config.json");
        var before = File.ReadAllBytes(path);

        var layout = SquadWorkspaceLayoutResolver.Resolve(workspace.RootPath)!;
        _ = SquadWorkspaceMutationSafety.Observe(workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(layout.Config.Status, Is.EqualTo(SquadWorkspaceConfigStatus.Valid));
            Assert.That(layout.StateBackend, Is.EqualTo("local"));
            Assert.That(layout.Config.HasUnknownProperties, Is.True);
            Assert.That(layout.RequiresReadOnly, Is.True);
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
        });
    }

    [Test]
    public void Resolve_ConfigReadFailure_IsNotMissingOrValid() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\config.json", """{"version":1}""");
        using var locked = new FileStream(workspace.GetPath(".squad", "config.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var layout = SquadWorkspaceLayoutResolver.Resolve(workspace.RootPath)!;

        Assert.Multiple(() => {
            Assert.That(layout.Config.Status, Is.EqualTo(SquadWorkspaceConfigStatus.Unreadable));
            Assert.That(layout.Config.Diagnostic, Does.Contain("could not be read"));
            Assert.That(layout.IsTeamStateResolved, Is.False);
            Assert.That(SquadWorkspaceMutationSafety.Observe(workspace.RootPath).ProtectCasting, Is.True);
        });
    }

    [Test]
    public void Resolve_ConfigPathIsDirectory_IsDiagnosedAsReadFailure() {
        using var workspace = new TestWorkspace();
        Directory.CreateDirectory(workspace.GetPath(".squad", "config.json"));
        var layout = SquadWorkspaceLayoutResolver.Resolve(workspace.RootPath)!;
        Assert.That(layout.Config.Status, Is.EqualTo(SquadWorkspaceConfigStatus.Unreadable));
        Assert.That(layout.RequiresReadOnly, Is.True);
    }

    [TestCase(".squad")]
    [TestCase(".ai-team")]
    public void Resolve_MissingConfig_PreservesDiscoveryWithoutCreatingConfig(string directoryName) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(Path.Combine(directoryName, "team.md"), "# Legacy team");
        Directory.CreateDirectory(workspace.GetPath("src", "nested"));

        var layout = SquadWorkspaceLayoutResolver.Resolve(workspace.GetPath("src", "nested"))!;

        Assert.Multiple(() => {
            Assert.That(layout.Config.Status, Is.EqualTo(SquadWorkspaceConfigStatus.Missing));
            Assert.That(layout.TeamSquadFolderPath, Is.EqualTo(workspace.GetPath(directoryName)));
            Assert.That(layout.DirectoryName, Is.EqualTo(directoryName));
            Assert.That(layout.RequiresReadOnly, Is.False);
            Assert.That(File.Exists(layout.ProjectConfigPath), Is.False);
        });
    }

    [TestCase(".squad")]
    [TestCase(".ai-team")]
    public void Resolve_LinkedTeam_PreservesPrecedenceOverLocalTeam(string directoryName) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\config.json", """{"version":1,"teamRoot":"linked"}""");
        workspace.CreateFile(".squad\\team.md", "# Local marker");
        workspace.CreateFile(Path.Combine("linked", directoryName, "team.md"), "# Linked team");

        var layout = SquadWorkspaceLayoutResolver.Resolve(workspace.RootPath)!;

        Assert.Multiple(() => {
            Assert.That(layout.TeamSquadFolderPath, Is.EqualTo(workspace.GetPath("linked", directoryName)));
            Assert.That(layout.IsRemote, Is.True);
            Assert.That(layout.RequiresReadOnly, Is.False);
        });
    }

    [TestCase("orphan")]
    [TestCase("two-layer")]
    [TestCase("future-store")]
    public void Resolve_UnsupportedBackend_DoesNotFallBackToLocalTeam(string backend) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\config.json", $$"""{"version":1,"teamRoot":"absent","stateBackend":"{{backend}}"}""");
        workspace.CreateFile(".squad\\team.md", "# Not authoritative");

        var layout = SquadWorkspaceLayoutResolver.Resolve(workspace.RootPath)!;

        Assert.Multiple(() => {
            Assert.That(layout.TeamSquadFolderPath, Is.EqualTo(workspace.GetPath("absent")));
            Assert.That(layout.IsTeamStateResolved, Is.False);
            Assert.That(layout.StateBackend, Is.EqualTo(backend));
            Assert.That(layout.RequiresReadOnly, Is.True);
            Assert.That(layout.ResolutionReason, Does.Contain("unsupported"));
            Assert.That(Directory.Exists(layout.TeamSquadFolderPath), Is.False);
        });
    }

    [Test]
    public void Resolve_InvalidTeamRoot_IsDiagnosedWithoutThrowing() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\config.json", """{"version":1,"teamRoot":"bad\u0000path","stateBackend":"local"}""");

        var layout = SquadWorkspaceLayoutResolver.Resolve(workspace.RootPath)!;

        Assert.That(layout.IsTeamStateResolved, Is.False);
        Assert.That(layout.RequiresReadOnly, Is.True);
        Assert.That(layout.ResolutionReason, Does.Contain("teamRoot is invalid"));
    }

    [Test]
    public void Resolve_UnknownStateLocation_IsNotLocalFallback() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\config.json", """{"version":1,"stateLocation":"future","stateBackend":"local"}""");
        workspace.CreateFile(".squad\\team.md", "# Not authoritative");

        var layout = SquadWorkspaceLayoutResolver.Resolve(workspace.RootPath)!;

        Assert.That(layout.StateLocation, Is.EqualTo("future"));
        Assert.That(layout.IsTeamStateResolved, Is.False);
        Assert.That(layout.RequiresReadOnly, Is.True);
        Assert.That(SquadWorkspaceMutationSafety.Observe(workspace.RootPath).ProtectCasting, Is.True);
    }

    [TestCase(".")]
    [TestCase("..")]
    [TestCase("owner/repo")]
    [TestCase("owner\\repo")]
    [TestCase("example.")]
    [TestCase("NUL")]
    [TestCase("COM1.txt")]
    [TestCase("example:stream")]
    public void Resolve_InvalidExternalKey_DoesNotAliasExistingLocalOrExternalTeam(string key) {
        using var workspace = new TestWorkspace();
        var originalAppData = Environment.GetEnvironmentVariable("APPDATA");
        Environment.SetEnvironmentVariable("APPDATA", workspace.GetPath("profile"));
        try {
            workspace.CreateFile(".squad\\config.json", JsonSerializer.Serialize(new {
                version = 1, stateLocation = "external", projectKey = key
            }));
            workspace.CreateFile(".squad\\team.md", "# Local marker");
            workspace.CreateFile("profile\\squad\\projects\\team.md", "# Projects is not a project");
            workspace.CreateFile("profile\\squad\\projects\\owner-repo\\team.md", "# Do not sanitize into this project");
            workspace.CreateFile("profile\\squad\\projects\\example\\team.md", "# Do not trim into this project");

            var layout = SquadWorkspaceLayoutResolver.Resolve(workspace.RootPath)!;

            Assert.Multiple(() => {
                Assert.That(layout.ProjectKey, Is.EqualTo(key));
                Assert.That(layout.IsTeamStateResolved, Is.False);
                Assert.That(layout.RequiresReadOnly, Is.True);
                Assert.That(layout.ResolutionReason, Does.Contain("projectKey is missing or invalid"));
            });
        }
        finally {
            Environment.SetEnvironmentVariable("APPDATA", originalAppData);
        }
    }

    [TestCase(null)]
    [TestCase("linked")]
    [TestCase("bad\0path")]
    public void Resolve_ExternalState_TakesPrecedenceAndDoesNotRequireTeamRoot(string? teamRoot) {
        using var workspace = new TestWorkspace();
        var originalAppData = Environment.GetEnvironmentVariable("APPDATA");
        Environment.SetEnvironmentVariable("APPDATA", workspace.GetPath("profile"));
        try {
            var config = new Dictionary<string, object> {
                ["version"] = 1, ["stateLocation"] = "external", ["projectKey"] = "example", ["stateBackend"] = "local"
            };
            if (teamRoot is not null)
                config["teamRoot"] = teamRoot;
            workspace.CreateFile(".squad\\config.json", JsonSerializer.Serialize(config));
            workspace.CreateFile(".squad\\team.md", "# Local marker");
            workspace.CreateFile("linked\\.squad\\team.md", "# Linked marker");
            workspace.CreateFile("profile\\squad\\projects\\example\\team.md", "# External team");

            var layout = SquadWorkspaceLayoutResolver.Resolve(workspace.RootPath)!;

            Assert.Multiple(() => {
                Assert.That(layout.TeamSquadFolderPath, Is.EqualTo(workspace.GetPath("profile", "squad", "projects", "example")));
                Assert.That(layout.StateLocation, Is.EqualTo("external"));
                Assert.That(layout.ProjectKey, Is.EqualTo("example"));
                Assert.That(layout.StateBackend, Is.EqualTo("local"));
                Assert.That(layout.IsRemote, Is.True);
                Assert.That(layout.IsTeamStateResolved, Is.True);
                Assert.That(layout.RequiresReadOnly, Is.False);
                Assert.That(SquadWorkspaceMutationSafety.Observe(workspace.RootPath).ProtectCasting, Is.False);
            });
        }
        finally {
            Environment.SetEnvironmentVariable("APPDATA", originalAppData);
        }
    }
}
