using System.IO;

namespace SquadDash.Tests;

[TestFixture, NonParallelizable]
internal sealed class SquadInstallationStateServiceTests {
    [TestCase("""{"version":1}""")]
    [TestCase("""{"version":1,"teamRoot":".squad"}""")]
    [TestCase("""{"version":1,"teamRoot":".","stateBackend":"local","projectKey":"example"}""")]
    public void GetState_UninitializedLocalConfig_IsNotInstalledAndObservationDoesNotWrite(string config) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\config.json", config);
        var roots = new Dictionary<string, string> { ["workspace"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);
        var candidate = CreateResolvedCandidate(workspace.RootPath, isAvailable: true) with { Version = "0.13.0" };

        var state = new SquadInstallationStateService().GetState(workspace.RootPath, candidate);

        Assert.Multiple(() => {
            Assert.That(state.IsWorkspaceInitialized, Is.False);
            Assert.That(state.IsSquadInstalledForActiveDirectory, Is.False);
            Assert.That(state.HasLocalCliCommand, Is.True);
            Assert.That(state.WorkspaceLayout!.IsTeamStateResolved, Is.True);
            Assert.That(state.RequiresReadOnly, Is.False);
            Assert.That(state.MutationSafety!.ProtectCasting, Is.False);
            Assert.That(state.SquadFolderPath, Is.EqualTo(workspace.GetPath(".squad")));
            Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
        });
    }

    [TestCase(false, false, false)]
    [TestCase(true, false, false)]
    [TestCase(false, true, false)]
    [TestCase(true, true, true)]
    public void GetState_RequiresWorkspaceInitializationAndLocalCli(
        bool hasTeamFile,
        bool hasLocalCli,
        bool expectedInstalled) {
        using var workspace = new TestWorkspace();

        if (hasTeamFile)
            workspace.CreateFile(Path.Combine(".squad", "team.md"), "# Team");

        if (hasLocalCli)
            workspace.CreateFile(Path.Combine("node_modules", ".bin", "squad.cmd"), "@echo off");

        var service = new SquadInstallationStateService();

        var state = service.GetState(
            workspace.RootPath + Path.DirectorySeparatorChar,
            CreateResolvedCandidate(
                workspace.RootPath,
                isAvailable: hasLocalCli,
                executablePath: workspace.GetPath("node_modules", ".bin", "squad.cmd")));

        Assert.Multiple(() => {
            Assert.That(state.ActiveDirectory, Is.EqualTo(workspace.RootPath));
            Assert.That(state.IsWorkspaceInitialized, Is.EqualTo(hasTeamFile));
            Assert.That(state.HasLocalCliCommand, Is.EqualTo(hasLocalCli));
            Assert.That(state.IsSquadInstalledForActiveDirectory, Is.EqualTo(expectedInstalled));
        });
    }

    [Test]
    public void GetState_TreatsWorkspaceLocalCliEntryAsInstalled_WhenBinShimIsMissing() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(Path.Combine(".squad", "team.md"), "# Team");
        workspace.CreateFile(SquadCliCommands.LocalCliEntryPath, "console.log('squad');");

        var service = new SquadInstallationStateService();

        var state = service.GetState(
            workspace.RootPath,
            CreateResolvedCandidate(
                workspace.RootPath,
                isAvailable: true,
                executablePath: "node",
                entryScriptPath: workspace.GetPath("node_modules", "@bradygaster", "squad-cli", "dist", "cli-entry.js")));

        Assert.Multiple(() => {
            Assert.That(state.HasLocalCliCommand, Is.True);
            Assert.That(state.IsSquadInstalledForActiveDirectory, Is.True);
            Assert.That(
                state.LocalSquadCommandPath,
                Is.EqualTo(workspace.GetPath("node_modules", "@bradygaster", "squad-cli", "dist", "cli-entry.js")));
        });
    }

    [Test]
    public void DiagnosticsFormatter_ReportsInstallChecklistPaths() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(Path.Combine(".squad", "team.md"), "# Team");
        workspace.CreateFile("package.json", "{}");

        var state = new SquadInstallationStateService().GetState(
            workspace.RootPath,
            CreateResolvedCandidate(workspace.RootPath, isAvailable: false));

        var diagnostics = SquadInstallDiagnosticsFormatter.Build(state);

        Assert.Multiple(() => {
            Assert.That(diagnostics, Does.Contain($"Workspace: {workspace.RootPath}"));
            Assert.That(diagnostics, Does.Contain(".squad/team.md: found"));
            Assert.That(diagnostics, Does.Contain("workspace package.json: found"));
            Assert.That(diagnostics, Does.Contain("workspace-local Squad CLI shim: missing"));
            Assert.That(diagnostics, Does.Contain("workspace-local Squad CLI entry: missing"));
            Assert.That(diagnostics, Does.Contain($"resolved .squad path: {workspace.GetPath(".squad")}"));
            Assert.That(diagnostics, Does.Contain("SquadDash workspace status: selected CLI unavailable"));
        });
    }

    [Test]
    public void DiagnosticsFormatter_ReportsCliEntryFound_WhenShimIsMissing() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(Path.Combine(".squad", "team.md"), "# Team");
        workspace.CreateFile(SquadCliCommands.LocalCliEntryPath, "console.log('squad');");

        var state = new SquadInstallationStateService().GetState(
            workspace.RootPath,
            CreateResolvedCandidate(
                workspace.RootPath,
                isAvailable: true,
                executablePath: "node",
                entryScriptPath: workspace.GetPath("node_modules", "@bradygaster", "squad-cli", "dist", "cli-entry.js")));

        var diagnostics = SquadInstallDiagnosticsFormatter.Build(state);

        Assert.Multiple(() => {
            Assert.That(diagnostics, Does.Contain("workspace-local Squad CLI shim: missing"));
            Assert.That(diagnostics, Does.Contain("workspace-local Squad CLI entry: found"));
            Assert.That(diagnostics, Does.Contain("SquadDash workspace status: ready"));
        });
    }

    [Test]
    public void DiagnosticsFormatter_DistinguishesSelectedGlobalCliFromQualifiedLegacyLocalCli() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(Path.Combine(".squad", "team.md"), "# Team");
        workspace.CreateFile(Path.Combine(".squad", "casting", "policy.json"),
            """{"universe_allowlist":["*"],"max_capacity":25}""");
        workspace.CreateFile(Path.Combine("node_modules", ".bin", "squad.cmd"), "@echo off");
        workspace.CreateFile(SquadCliCommands.LocalCliEntryPath, "console.log('legacy squad');");
        workspace.CreateFile(SquadCliCommands.LocalCliPackagePath,
            """{"name":"@bradygaster/squad-cli","version":"0.8.25"}""");
        var selectedCommand = workspace.GetPath("global-npm", "squad.cmd");
        var candidate = CreateResolvedCandidate(
            workspace.RootPath, isAvailable: true, executablePath: selectedCommand) with {
            SelectionMode = CliSelectionMode.GlobalNpm,
            DetectedSource = CliInstallSource.GlobalNpm,
            Version = "0.13.0"
        };

        var state = new SquadInstallationStateService().GetState(workspace.RootPath, candidate);
        var diagnostics = SquadInstallDiagnosticsFormatter.Build(state);

        Assert.Multiple(() => {
            Assert.That(state.MutationSafety!.ProtectCasting, Is.False);
            Assert.That(state.IsSquadInstalledForActiveDirectory, Is.True);
            Assert.That(diagnostics, Does.Contain("workspace package.json: missing"));
            Assert.That(diagnostics, Does.Contain($"selected CLI command: {selectedCommand}"));
            Assert.That(diagnostics, Does.Contain("selected CLI available: yes"));
            Assert.That(diagnostics, Does.Contain("selected CLI source: global npm"));
            Assert.That(diagnostics, Does.Contain("selected CLI version: 0.13.0"));
            Assert.That(diagnostics, Does.Contain("workspace-local CLI files: shim and entry found"));
            Assert.That(diagnostics, Does.Contain("workspace-local CLI version: 0.8.25"));
            Assert.That(diagnostics, Does.Contain("SquadDash workspace status: ready"));
            Assert.That(diagnostics, Does.Contain("casting state access: normal"));
        });
    }

    [Test]
    public void GetState_PrefersLocalTeamFile_WhenConfiguredTeamRootHasNoTeamFile() {
        using var workspace = new TestWorkspace();
        var globalSquadRoot = workspace.GetPath("appdata", "squad");
        Directory.CreateDirectory(globalSquadRoot);
        workspace.CreateFile(Path.Combine(".squad", "config.json"),
            $$"""
              {
                "version": 1,
                "teamRoot": "{{globalSquadRoot.Replace("\\", "\\\\")}}"
              }
              """);
        workspace.CreateFile(Path.Combine(".squad", "team.md"), "# Local Team");
        workspace.CreateFile(SquadCliCommands.LocalCliEntryPath, "console.log('squad');");

        var service = new SquadInstallationStateService();

        var state = service.GetState(
            workspace.RootPath,
            CreateResolvedCandidate(workspace.RootPath, isAvailable: true));

        Assert.Multiple(() => {
            Assert.That(state.IsWorkspaceInitialized, Is.True);
            Assert.That(state.IsSquadInstalledForActiveDirectory, Is.True);
            Assert.That(state.UsesRemoteTeamRoot, Is.False);
            Assert.That(state.SquadFolderPath, Is.EqualTo(workspace.GetPath(".squad")));
            Assert.That(state.TeamFilePath, Is.EqualTo(workspace.GetPath(".squad", "team.md")));
        });
    }

    [Test]
    public void GetState_DetectsPackageManifestSeparately() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile("package.json", "{}");

        var service = new SquadInstallationStateService();

        var state = service.GetState(
            workspace.RootPath,
            CreateResolvedCandidate(workspace.RootPath, isAvailable: false));

        Assert.That(state.HasPackageManifest, Is.True);
        Assert.That(state.IsSquadInstalledForActiveDirectory, Is.False);
    }

    [Test]
    public void GetState_UsesRemoteTeamRootFromSquadConfig() {
        using var workspace = new TestWorkspace();
        var remoteTeamRoot = workspace.GetPath("remote-state", ".squad");
        Directory.CreateDirectory(remoteTeamRoot);
        workspace.CreateFile(Path.Combine(".squad", "config.json"),
            $$"""
              {
                "version": 1,
                "teamRoot": "{{Path.GetRelativePath(workspace.RootPath, remoteTeamRoot).Replace('\\', '/')}}",
                "stateBackend": "orphan"
              }
              """);
        workspace.CreateFile(Path.Combine("remote-state", ".squad", "team.md"), "# Remote Team");
        workspace.CreateFile(Path.Combine("node_modules", ".bin", "squad.cmd"), "@echo off");

        var service = new SquadInstallationStateService();

        var state = service.GetState(
            workspace.RootPath,
            CreateResolvedCandidate(workspace.RootPath, isAvailable: true));

        Assert.Multiple(() => {
            Assert.That(state.IsWorkspaceInitialized, Is.True);
            Assert.That(state.IsSquadInstalledForActiveDirectory, Is.False);
            Assert.That(state.RequiresReadOnly, Is.True);
            Assert.That(state.MutationSafety!.ProtectCasting, Is.True);
            Assert.That(state.UsesRemoteTeamRoot, Is.True);
            Assert.That(state.StateBackend, Is.EqualTo("orphan"));
            Assert.That(state.SquadFolderPath, Is.EqualTo(remoteTeamRoot));
            Assert.That(state.TeamFilePath, Is.EqualTo(Path.Combine(remoteTeamRoot, "team.md")));
        });
    }

    [Test]
    public void GetState_UsesExternalStateLocationFromSquadConfig() {
        using var workspace = new TestWorkspace();
        var originalAppData = Environment.GetEnvironmentVariable("APPDATA");
        var appData = workspace.GetPath("appdata");
        Environment.SetEnvironmentVariable("APPDATA", appData);

        try {
            var externalStateDir = Path.Combine(appData, "squad", "projects", "external-repo");
            Directory.CreateDirectory(externalStateDir);
            workspace.CreateFile(Path.Combine(".squad", "config.json"),
                """
                {
                  "version": 1,
                  "teamRoot": ".",
                  "projectKey": "external-repo",
                  "stateLocation": "external"
                }
                """);
            File.WriteAllText(Path.Combine(externalStateDir, "team.md"), "# External Team");
            workspace.CreateFile(Path.Combine("node_modules", ".bin", "squad.cmd"), "@echo off");

            var service = new SquadInstallationStateService();

            var state = service.GetState(
                workspace.RootPath,
                CreateResolvedCandidate(workspace.RootPath, isAvailable: true));

            Assert.Multiple(() => {
                Assert.That(state.IsWorkspaceInitialized, Is.True);
                Assert.That(state.IsSquadInstalledForActiveDirectory, Is.True);
                Assert.That(state.UsesRemoteTeamRoot, Is.True);
                Assert.That(state.StateLocation, Is.EqualTo("external"));
                Assert.That(state.ProjectKey, Is.EqualTo("external-repo"));
                Assert.That(state.SquadFolderPath, Is.EqualTo(externalStateDir));
                Assert.That(state.TeamFilePath, Is.EqualTo(Path.Combine(externalStateDir, "team.md")));
            });
        }
        finally {
            Environment.SetEnvironmentVariable("APPDATA", originalAppData);
        }
    }

    [Test]
    public void GetState_DoesNotTreatExternalStateMarkerWithoutProjectKeyAsRepoRoot() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(Path.Combine(".squad", "config.json"),
            """
            {
              "version": 1,
              "teamRoot": ".",
              "stateLocation": "external"
            }
            """);
        workspace.CreateFile(Path.Combine(".squad", "team.md"), "# Local Marker Team");
        workspace.CreateFile(Path.Combine("node_modules", ".bin", "squad.cmd"), "@echo off");

        var service = new SquadInstallationStateService();

        var state = service.GetState(
            workspace.RootPath,
            CreateResolvedCandidate(workspace.RootPath, isAvailable: true));

        Assert.Multiple(() => {
            Assert.That(state.IsWorkspaceInitialized, Is.False);
            Assert.That(state.IsSquadInstalledForActiveDirectory, Is.False);
            Assert.That(state.RequiresReadOnly, Is.True);
            Assert.That(state.MutationSafety!.ProtectCasting, Is.True);
            Assert.That(state.SquadResolutionReason, Does.Contain("projectKey is missing or invalid"));
            Assert.That(state.SquadFolderPath, Is.EqualTo(workspace.GetPath(".squad")));
            Assert.That(state.TeamFilePath, Is.EqualTo(workspace.GetPath(".squad", "team.md")));
        });
    }

    [Test]
    public void GetState_TreatsDotTeamRootWithLocalSquadStateAsLocalWorkspace() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(Path.Combine(".squad", "config.json"),
            """
            {
              "version": 1,
              "teamRoot": "."
            }
            """);
        workspace.CreateFile(Path.Combine(".squad", "team.md"), "# Local Team");
        workspace.CreateFile(Path.Combine("node_modules", ".bin", "squad.cmd"), "@echo off");

        var service = new SquadInstallationStateService();

        var state = service.GetState(
            workspace.RootPath,
            CreateResolvedCandidate(workspace.RootPath, isAvailable: true));

        Assert.Multiple(() => {
            Assert.That(state.IsWorkspaceInitialized, Is.True);
            Assert.That(state.IsSquadInstalledForActiveDirectory, Is.True);
            Assert.That(state.UsesRemoteTeamRoot, Is.False);
            Assert.That(state.SquadFolderPath, Is.EqualTo(workspace.GetPath(".squad")));
            Assert.That(state.TeamFilePath, Is.EqualTo(workspace.GetPath(".squad", "team.md")));
        });
    }

    [Test]
    public void GetState_IgnoresRemoteTeamRootConfigWithoutVersion() {
        using var workspace = new TestWorkspace();
        var remoteTeamRoot = workspace.GetPath("remote-state", ".squad");
        Directory.CreateDirectory(remoteTeamRoot);
        workspace.CreateFile(Path.Combine(".squad", "config.json"),
            $$"""
              {
                "teamRoot": "{{Path.GetRelativePath(workspace.RootPath, remoteTeamRoot).Replace('\\', '/')}}"
              }
              """);
        workspace.CreateFile(Path.Combine("remote-state", ".squad", "team.md"), "# Remote Team");

        var service = new SquadInstallationStateService();

        var state = service.GetState(
            workspace.RootPath,
            CreateResolvedCandidate(workspace.RootPath, isAvailable: false));

        Assert.Multiple(() => {
            Assert.That(state.UsesRemoteTeamRoot, Is.False);
            Assert.That(state.SquadFolderPath, Is.EqualTo(workspace.GetPath(".squad")));
            Assert.That(state.IsWorkspaceInitialized, Is.False);
            Assert.That(state.WorkspaceLayout!.Config.Status, Is.EqualTo(SquadWorkspaceConfigStatus.Invalid));
            Assert.That(state.RequiresReadOnly, Is.True);
        });
    }

    [TestCase("0.12.0", SquadRuntimeLane.Legacy012)]
    [TestCase("0.13.1", SquadRuntimeLane.Legacy013)]
    [TestCase("1.4.0", SquadRuntimeLane.One)]
    [TestCase("2.0.0", SquadRuntimeLane.Two)]
    public void GetState_MinimalProjectConfig_IsIndependentOfSelectedCli(string cliVersion, SquadRuntimeLane lane) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\config.json", """{"version":1}""");
        workspace.CreateFile(".squad\\team.md", "# Legacy team");
        var candidate = CreateResolvedCandidate(workspace.RootPath, true) with { Version = cliVersion };

        var state = new SquadInstallationStateService().GetState(workspace.RootPath, candidate);
        var diagnostics = SquadInstallDiagnosticsFormatter.Build(state);

        Assert.Multiple(() => {
            Assert.That(state.IsWorkspaceInitialized, Is.True);
            Assert.That(state.IsSquadInstalledForActiveDirectory, Is.True);
            Assert.That(state.StateBackend, Is.Null);
            Assert.That(state.RequiresReadOnly, Is.False);
            Assert.That(state.MutationSafety!.ProtectCasting, Is.False);
            Assert.That(state.MutationSafety.Diagnostic, Does.Contain("legacy"));
            Assert.That(state.RuntimeAssessment!.Lane, Is.EqualTo(lane));
            Assert.That(diagnostics, Does.Contain($"selected CLI version: {cliVersion}"));
            Assert.That(diagnostics, Does.Contain("config schema version (not CLI version): 1"));
            Assert.That(diagnostics, Does.Contain("project config: Valid"));
        });
    }

    [TestCase("local", true)]
    [TestCase("orphan", false)]
    [TestCase("two-layer", false)]
    [TestCase("future-store", false)]
    public void GetState_BackendWithoutTeamRoot_IsRetainedAndAssessed(string backend, bool supported) {
        using var workspace = new TestWorkspace();
        var config = $$"""{"version":1,"stateBackend":"{{backend}}"}""";
        workspace.CreateFile(".squad\\config.json", config);
        workspace.CreateFile(".squad\\team.md", "# Observed team");

        var state = new SquadInstallationStateService().GetState(
            workspace.RootPath, CreateResolvedCandidate(workspace.RootPath, true));
        var diagnostics = SquadInstallDiagnosticsFormatter.Build(state);

        Assert.Multiple(() => {
            Assert.That(state.StateBackend, Is.EqualTo(backend));
            Assert.That(state.IsWorkspaceInitialized, Is.True, "Existing files remain inspectable; this does not grant mutation.");
            Assert.That(state.IsSquadInstalledForActiveDirectory, Is.EqualTo(supported));
            Assert.That(state.RequiresReadOnly, Is.EqualTo(!supported));
            Assert.That(state.MutationSafety!.ProtectCasting, Is.EqualTo(!supported));
            Assert.That(diagnostics, Does.Contain($"state backend: {backend}"));
            Assert.That(diagnostics, Does.Contain($"state backend supported: {(supported ? "yes" : "no")}"));
            Assert.That(File.ReadAllText(workspace.GetPath(".squad", "config.json")), Is.EqualTo(config));
        });
    }

    [TestCase("{", "Malformed")]
    [TestCase("[]", "JSON object")]
    [TestCase("""{"version":"2"}""", "'version'")]
    [TestCase("""{"version":1,"teamRoot":false}""", "'teamRoot'")]
    [TestCase("""{"version":1,"stateBackend":7}""", "'stateBackend'")]
    [TestCase("""{"version":1,"stateLocation":{}}""", "'stateLocation'")]
    [TestCase("""{"version":1,"projectKey":[]}""", "'projectKey'")]
    public void GetState_InvalidConfig_DiagnosesInsteadOfInitializingLocalFallback(string config, string diagnostic) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\config.json", config);
        workspace.CreateFile(".squad\\team.md", "# Inspection only");

        var state = new SquadInstallationStateService().GetState(
            workspace.RootPath, CreateResolvedCandidate(workspace.RootPath, true));
        var diagnostics = SquadInstallDiagnosticsFormatter.Build(state);

        Assert.Multiple(() => {
            Assert.That(state.IsWorkspaceInitialized, Is.False);
            Assert.That(state.IsSquadInstalledForActiveDirectory, Is.False);
            Assert.That(state.RequiresReadOnly, Is.True);
            Assert.That(state.MutationSafety!.ProtectCasting, Is.True);
            Assert.That(state.TeamFilePath, Is.EqualTo(workspace.GetPath(".squad", "team.md")));
            Assert.That(diagnostics, Does.Contain(".squad/team.md: found"));
            Assert.That(diagnostics, Does.Contain("workspace initialized: no"));
            Assert.That(diagnostics, Does.Contain("project config: Invalid"));
            Assert.That(diagnostics, Does.Contain(diagnostic));
        });
    }

    [TestCase(null)]
    [TestCase("..")]
    [TestCase("owner/repo")]
    [TestCase("missing-project")]
    [TestCase("empty-project")]
    public void GetState_UnavailableExternalState_NeverInitializesFromLocalMarker(string? key) {
        using var workspace = new TestWorkspace();
        var originalAppData = Environment.GetEnvironmentVariable("APPDATA");
        Environment.SetEnvironmentVariable("APPDATA", workspace.GetPath("profile"));
        try {
            workspace.CreateFile(".squad\\config.json", System.Text.Json.JsonSerializer.Serialize(new {
                version = 1, stateLocation = "external", projectKey = key
            }));
            workspace.CreateFile(".squad\\team.md", "# Local marker");
            workspace.CreateFile("profile\\squad\\projects\\owner-repo\\team.md", "# Must not alias invalid key");
            Directory.CreateDirectory(workspace.GetPath("profile", "squad", "projects", "empty-project"));

            var state = new SquadInstallationStateService().GetState(
                workspace.RootPath, CreateResolvedCandidate(workspace.RootPath, true));

            Assert.Multiple(() => {
                Assert.That(state.IsWorkspaceInitialized, Is.False);
                Assert.That(state.IsSquadInstalledForActiveDirectory, Is.False);
                Assert.That(state.StateLocation, Is.EqualTo("external"));
                Assert.That(state.RequiresReadOnly, Is.True);
                Assert.That(state.MutationSafety!.ProtectCasting, Is.True);
                Assert.That(Directory.Exists(workspace.GetPath("profile", "squad", "projects", "missing-project")), Is.False);
            });
        }
        finally {
            Environment.SetEnvironmentVariable("APPDATA", originalAppData);
        }
    }

    [TestCase("""{"version":1,"future":{"untouched":[1,true,null]}}""", "unqualified state metadata")]
    [TestCase("""{"version":999}""", "config schema")]
    public void GetState_UnqualifiedConfig_IsInspectableButReadOnly(string config, string diagnostic) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\config.json", config);
        workspace.CreateFile(".squad\\team.md", "# Existing team");
        var state = new SquadInstallationStateService().GetState(
            workspace.RootPath, CreateResolvedCandidate(workspace.RootPath, true));

        Assert.Multiple(() => {
            Assert.That(state.IsWorkspaceInitialized, Is.True);
            Assert.That(state.WorkspaceLayout!.Config.Status, Is.EqualTo(SquadWorkspaceConfigStatus.Valid));
            Assert.That(state.RequiresReadOnly, Is.True);
            Assert.That(state.MutationSafety!.Diagnostic, Does.Contain(diagnostic));
            Assert.That(File.ReadAllText(workspace.GetPath(".squad", "config.json")), Is.EqualTo(config));
        });
    }

    [TestCase("orphan")]
    [TestCase("two-layer")]
    [TestCase("future-store")]
    public void GetState_UnsupportedBackendInLinkedTarget_DoesNotGrantInstalledStatus(string backend) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\config.json", """{"version":1,"teamRoot":"linked"}""");
        workspace.CreateFile("linked\\.squad\\team.md", "# Inspectable linked team");
        workspace.CreateFile("linked\\.squad\\config.json", $$"""{"version":1,"stateBackend":"{{backend}}"}""");

        var state = new SquadInstallationStateService().GetState(
            workspace.RootPath, CreateResolvedCandidate(workspace.RootPath, true));

        Assert.Multiple(() => {
            Assert.That(state.IsWorkspaceInitialized, Is.True);
            Assert.That(state.TeamFilePath, Is.EqualTo(workspace.GetPath("linked", ".squad", "team.md")));
            Assert.That(state.IsSquadInstalledForActiveDirectory, Is.False);
            Assert.That(state.RequiresReadOnly, Is.True);
            Assert.That(state.MutationSafety!.ProtectCasting, Is.True);
            Assert.That(SquadInstallDiagnosticsFormatter.Build(state), Does.Contain($"backend '{backend}' is unsupported"));
        });
    }

    [Test]
    public void GetState_UnreadableConfig_RemainsInspectableAndDiagnosed() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\config.json", """{"version":1}""");
        workspace.CreateFile(".squad\\team.md", "# Inspectable team");
        using var locked = new FileStream(workspace.GetPath(".squad", "config.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var state = new SquadInstallationStateService().GetState(
            workspace.RootPath, CreateResolvedCandidate(workspace.RootPath, true));
        var diagnostics = SquadInstallDiagnosticsFormatter.Build(state);

        Assert.Multiple(() => {
            Assert.That(state.IsWorkspaceInitialized, Is.False);
            Assert.That(state.IsSquadInstalledForActiveDirectory, Is.False);
            Assert.That(state.RequiresReadOnly, Is.True);
            Assert.That(diagnostics, Does.Contain("project config: Unreadable"));
            Assert.That(diagnostics, Does.Contain("could not be read"));
            Assert.That(diagnostics, Does.Contain("state backend supported: unknown"));
        });
    }

    private static ResolvedCliCandidate CreateResolvedCandidate(
        string workspaceRoot,
        bool isAvailable,
        string? executablePath = null,
        string? entryScriptPath = null)
    {
        var commandPath = executablePath ?? Path.Combine(workspaceRoot, "tools", "squad.cmd");
        return new ResolvedCliCandidate(
            SelectionMode: CliSelectionMode.Auto,
            DetectedSource: CliInstallSource.WorkspaceNpm,
            RuntimeType: entryScriptPath is null ? CliRuntimeType.NpmShim : CliRuntimeType.NodeScript,
            ExecutablePath: commandPath,
            EntryScriptPath: entryScriptPath,
            Version: "0.10.0",
            IsAvailable: isAvailable,
            AgentCmdSupport: CliCapabilityStatus.Supported,
            ProbeError: isAvailable ? null : "CLI unavailable",
            UpdateInstruction: new CliUpdateInstruction(null, false, null, null));
    }
}
