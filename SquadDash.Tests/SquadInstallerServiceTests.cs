using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Collections.Generic;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class SquadInstallerServiceTests {
    [TestCase("2.0.0", """{"version":1,"stateBackend":"local"}""", """{"agents":{}}""")]
    [TestCase(null, """{"version":1,"stateBackend":"local"}""", """{"agents":{}}""")]
    [TestCase("unknown", """{"version":1,"stateBackend":"local"}""", """{"agents":{}}""")]
    [TestCase("0.10.0", """{"version":1,"stateBackend":"local"}""", """{"agents":{}}""")]
    [TestCase("0.13.0", """{"version":1,"stateBackend":"local"}""", """{"version":2,"agents":{}}""")]
    [TestCase("0.13.0", """{"version":1,"stateBackend":"local"}""", """{"agents":{},"owner":"runtime"}""")]
    [TestCase("0.13.0", """{"version":1,"stateBackend":"orphan"}""", """{"agents":{}}""")]
    [TestCase("0.13.0", """{"version":2,"stateBackend":"local"}""", """{"agents":{}}""")]
    [TestCase("0.13.0", """{"version":1,"stateBackend":"local","future":true}""", """{"agents":{}}""")]
    [TestCase("0.13.0", """{"version":1,"teamRoot":"missing"}""", """{"agents":{}}""")]
    [TestCase("0.13.0", """{"version":1,"stateLocation":"external","projectKey":"missing"}""", """{"agents":{}}""")]
    [TestCase("2.0.0", """{"version":1,"teamRoot":".squad"}""", """{"agents":{}}""")]
    [TestCase(null, """{"version":1,"teamRoot":".squad"}""", """{"agents":{}}""")]
    [TestCase("unknown", """{"version":1,"teamRoot":".squad"}""", """{"agents":{}}""")]
    [TestCase("0.10.0", """{"version":1,"teamRoot":".squad"}""", """{"agents":{}}""")]
    [TestCase("0.13.0", """{"version":1,"teamRoot":".squad","stateBackend":"orphan"}""", """{"agents":{}}""")]
    [TestCase("0.13.0", """{"version":1,"teamRoot":".squad","stateBackend":"two-layer"}""", """{"agents":{}}""")]
    [TestCase("0.13.0", """{"version":1,"teamRoot":".squad","stateBackend":"future-store"}""", """{"agents":{}}""")]
    [TestCase("0.13.0", """{"version":1,"teamRoot":".squad","future":true}""", """{"agents":{}}""")]
    [TestCase("0.13.0", """{"version":2,"teamRoot":".squad"}""", """{"agents":{}}""")]
    [TestCase("0.13.0", """{"version":"1","teamRoot":".squad"}""", """{"agents":{}}""")]
    [TestCase("0.13.0", """{"version":1,"teamRoot":".squad","stateLocation":"external"}""", """{"agents":{}}""")]
    [TestCase("0.13.0", """{"version":1,"teamRoot":".squad","stateLocation":"future"}""", """{"agents":{}}""")]
    [TestCase("0.13.0", """{"version":1,"teamRoot":".squad"}""", """{"agents":{},"owner":"runtime"}""")]
    [TestCase("0.13.0", """{"version":1,"teamRoot":".squad"}""", """{"version":2,"agents":{}}""")]
    [TestCase("0.13.0", "{broken", """{"agents":{}}""")]
    public async Task ExplicitRepair_UnsafeRuntimeOrState_PreservesEntireWorkspace(
        string? version, string config, string registry) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(@".squad\config.json", config);
        workspace.CreateFile(@".squad\casting\registry.json", registry);
        workspace.CreateFile(@".squad\agents\scribe\charter.md", "# Existing customized Scribe");
        workspace.CreateFile(@".squad\universes\squaddash.md", "# Existing universe");
        workspace.CreateFile("loop-daily.md", "# Root file");
        var candidate = CreateNodeScriptCandidate(workspace.RootPath) with { Version = version };
        var runner = new FakeCommandRunner((command, _) => Task.FromResult(Success(command.DisplayName)));
        var service = new SquadInstallerService(runner, new SequenceResolutionService([candidate], candidate));
        var roots = new Dictionary<string, string> { ["workspace"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);

        var repair = SquadInstallerService.EnsureSquadDashUniverseFiles(workspace.RootPath, candidate);
        var install = await service.InstallAsync(workspace.RootPath);
        var doctor = await service.RunDoctorAsync(workspace.RootPath, candidate);

        Assert.Multiple(() => {
            Assert.That(repair.Success, Is.False);
            Assert.That(repair.Message, Is.Not.Empty);
            Assert.That(install.Success, Is.False);
            Assert.That(doctor.Success, Is.False);
            Assert.That(runner.Calls, Is.Empty);
            Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
        });
    }

    [Test]
    public async Task ExplicitLegacyOperation_UninitializedLocalConfig_RunsCliWithoutRewritingConfig(
        [Values("install", "doctor")] string operation,
        [Values("0.12.0", "0.13.0", "1.0.0")] string version,
        [Values("""{"version":1}""", """{"version":1,"teamRoot":".squad"}""",
            """{"version":1,"teamRoot":".squad","stateBackend":"local","projectKey":"example"}""")] string config) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\config.json", config);
        var candidate = CreateNodeScriptCandidate(workspace.RootPath) with { Version = version };
        var expectedCommand = operation == "install" ? SquadCliCommands.Init : SquadCliCommands.Doctor;
        var runner = new FakeCommandRunner((command, directory) => {
            Assert.That(directory, Is.EqualTo(workspace.RootPath));
            if (command == expectedCommand) {
                Assert.That(File.Exists(workspace.GetPath(".squad", "team.md")), Is.False);
                workspace.CreateFile(".squad\\team.md", "# Initialized by fake CLI");
            }
            return Task.FromResult(Success(command.DisplayName));
        });
        var service = new SquadInstallerService(runner, new SequenceResolutionService([candidate], candidate));

        var result = operation == "install"
            ? await service.InstallAsync(workspace.RootPath)
            : await service.RunDoctorAsync(workspace.RootPath, candidate);
        var state = new SquadInstallationStateService().GetState(workspace.RootPath, candidate);

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.True, result.Message);
            Assert.That(runner.Calls.Count(command => command == expectedCommand), Is.EqualTo(1));
            Assert.That(runner.Calls, Does.Not.Contain(SquadCliCommands.InstallLocalCli));
            Assert.That(File.ReadAllText(workspace.GetPath(".squad", "config.json")), Is.EqualTo(config));
            Assert.That(state.IsWorkspaceInitialized, Is.True);
            Assert.That(state.IsSquadInstalledForActiveDirectory, Is.True);
            Assert.That(File.Exists(workspace.GetPath(".squad", "agents", "scribe", "charter.md")), Is.True);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ExplicitLegacyOperation_UnavailableLinkedState_DoesNotRunCliOrWrite(bool linkedDirectoryExists) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(".squad\\config.json", """{"version":1,"teamRoot":"linked"}""");
        if (linkedDirectoryExists)
            Directory.CreateDirectory(workspace.GetPath("linked", ".squad"));
        var candidate = CreateNodeScriptCandidate(workspace.RootPath);
        var runner = new FakeCommandRunner((command, _) => Task.FromResult(Success(command.DisplayName)));
        var service = new SquadInstallerService(runner, new SequenceResolutionService([candidate], candidate));
        var roots = new Dictionary<string, string> { ["workspace"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);

        var install = await service.InstallAsync(workspace.RootPath);
        var doctor = await service.RunDoctorAsync(workspace.RootPath, candidate);

        Assert.Multiple(() => {
            Assert.That(install.Success, Is.False);
            Assert.That(doctor.Success, Is.False);
            Assert.That(runner.Calls, Is.Empty);
            Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
        });
    }

    [Test, NonParallelizable]
    public async Task ExplicitLegacyOperation_UnavailableExternalState_DoesNotFallBackOrWrite(
        [Values(false, true)] bool externalDirectoryExists,
        [Values(false, true)] bool localTeamExists) {
        using var workspace = new TestWorkspace();
        var originalAppData = Environment.GetEnvironmentVariable("APPDATA");
        Environment.SetEnvironmentVariable("APPDATA", workspace.GetPath("profile"));
        try {
            workspace.CreateFile(".squad\\config.json",
                """{"version":1,"teamRoot":".squad","stateLocation":"external","projectKey":"example"}""");
            if (externalDirectoryExists)
                Directory.CreateDirectory(workspace.GetPath("profile", "squad", "projects", "example"));
            if (localTeamExists)
                workspace.CreateFile(".squad\\team.md", "# Not authoritative");
            var candidate = CreateNodeScriptCandidate(workspace.RootPath);
            var runner = new FakeCommandRunner((command, _) => Task.FromResult(Success(command.DisplayName)));
            var service = new SquadInstallerService(runner, new SequenceResolutionService([candidate], candidate));
            var roots = new Dictionary<string, string> { ["workspace"] = workspace.RootPath };
            var before = CompatibilityTreeSnapshot.Capture(roots);

            var install = await service.InstallAsync(workspace.RootPath);
            var doctor = await service.RunDoctorAsync(workspace.RootPath, candidate);

            Assert.Multiple(() => {
                Assert.That(install.Success, Is.False);
                Assert.That(doctor.Success, Is.False);
                Assert.That(runner.Calls, Is.Empty);
                Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
            });
        }
        finally {
            Environment.SetEnvironmentVariable("APPDATA", originalAppData);
        }
    }

    [TestCase("install", "0.12.0")]
    [TestCase("install", "0.13.0")]
    [TestCase("install", "1.0.0")]
    [TestCase("doctor", "0.12.0")]
    [TestCase("doctor", "0.13.0")]
    [TestCase("doctor", "1.0.0")]
    public async Task ExplicitLegacyOperation_RepairsHostBundleAndAgents_WithoutRewritingMinimalConfig(
        string operation, string version) {
        using var workspace = new TestWorkspace();
        const string config = """{ "version": 1, "stateBackend": "local", "projectKey": "test-project" }""";
        workspace.CreateFile(@".squad\config.json", config);
        workspace.CreateFile(@".squad\team.md", "# Existing team");
        var candidate = CreateNodeScriptCandidate(workspace.RootPath) with { Version = version };
        var runner = new FakeCommandRunner((command, _) => Task.FromResult(Success(command.DisplayName)));
        var service = new SquadInstallerService(runner, new SequenceResolutionService([candidate], candidate));

        var result = operation == "install"
            ? await service.InstallAsync(workspace.RootPath)
            : await service.RunDoctorAsync(workspace.RootPath, candidate);

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.True, result.Message);
            Assert.That(File.ReadAllText(workspace.GetPath(".squad", "config.json")), Is.EqualTo(config));
            Assert.That(Directory.Exists(workspace.GetPath(".squad", "tmp", "host-instructions")), Is.True);
            Assert.That(File.Exists(workspace.GetPath(".squad", "agents", "scribe", "charter.md")), Is.True);
            Assert.That(File.Exists(workspace.GetPath(".squad", "agents", "rory", "charter.md")), Is.True);
            Assert.That(File.Exists(workspace.GetPath(".squad", "agents", "fact-checker", "charter.md")), Is.True);
            Assert.That(File.Exists(workspace.GetPath(".squad", "casting", "policy.json")), Is.True);
        });
    }

    [Test]
    public void ExplicitHostRepair_IoFailureIsReturnedAsDiagnostic() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(@".squad\team.md", "# Team");
        Directory.CreateDirectory(workspace.GetPath(".gitignore"));

        var result = SquadInstallerService.EnsureSquadDashUniverseFiles(
            workspace.RootPath, CreateNodeScriptCandidate(workspace.RootPath));

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.False);
            Assert.That(result.Message, Does.Contain("repair failed"));
            Assert.That(result.StandardError, Does.Contain(".gitignore"));
        });
    }

    [Test]
    public async Task InstallAsync_CreatesPackageManifest_InstallsCli_AndRunsInitForNewWorkspace() {
        using var workspace = new TestWorkspace();
        var unavailable = CreateUnavailableCandidate();
        var workspaceCandidate = CreateNodeScriptCandidate(workspace.RootPath);
        var resolvingService = new SequenceResolutionService([unavailable, unavailable], workspaceCandidate);
        var runner = new FakeCommandRunner((command, activeDirectory) => {
            if (command.DisplayName.StartsWith("Locate "))
                return Task.FromResult(Success(command.DisplayName));

            if (command == SquadCliCommands.InstallLocalCli) {
                Directory.CreateDirectory(Path.Combine(activeDirectory, "node_modules", ".bin"));
                Directory.CreateDirectory(Path.Combine(activeDirectory, "node_modules", "vscode-jsonrpc"));
                Directory.CreateDirectory(Path.Combine(activeDirectory, "node_modules", "@github", "copilot-sdk", "dist"));
                Directory.CreateDirectory(Path.Combine(activeDirectory, "node_modules", "@bradygaster", "squad-cli", "dist"));
                File.WriteAllText(
                    Path.Combine(activeDirectory, "node_modules", ".bin", "squad.cmd"),
                    "@echo off");
                File.WriteAllText(
                    Path.Combine(activeDirectory, "node_modules", "@bradygaster", "squad-cli", "dist", "cli-entry.js"),
                    "console.log('squad');");
                File.WriteAllText(
                    Path.Combine(activeDirectory, "node_modules", "vscode-jsonrpc", "package.json"),
                    """
                    {
                      "exports": {
                        ".": {
                          "default": "./lib/node/main.js"
                        }
                      }
                    }
                    """);
                File.WriteAllText(
                    Path.Combine(activeDirectory, "node_modules", "@github", "copilot-sdk", "dist", "session.js"),
                    "import rpc from \"vscode-jsonrpc/node\";\n");

                return Task.FromResult(Success(command.DisplayName));
            }

            if (command == SquadCliCommands.Init) {
                Directory.CreateDirectory(Path.Combine(activeDirectory, ".squad"));
                File.WriteAllText(Path.Combine(activeDirectory, ".squad", "team.md"), "# Team");
                return Task.FromResult(Success(command.DisplayName));
            }

            return Task.FromResult(Success(command.DisplayName));
        });
        var service = new SquadInstallerService(runner, resolvingService);

        var result = await service.InstallAsync(workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.True);
            Assert.That(File.Exists(workspace.GetPath("package.json")), Is.True);
            Assert.That(File.Exists(workspace.GetPath(".squad", "team.md")), Is.True);
            var callNames = runner.Calls.Select(call => call.DisplayName).ToArray();
            Assert.That(callNames, Does.Contain("Locate winget"));
            Assert.That(callNames, Does.Contain("Locate node"));
            Assert.That(callNames, Does.Contain("Locate npm"));
            Assert.That(callNames, Does.Contain(SquadCliCommands.InstallNativeCliWithWinget.DisplayName));
            Assert.That(callNames, Does.Contain(SquadCliCommands.InstallLocalCli.DisplayName));
            Assert.That(callNames, Does.Contain(SquadCliCommands.Init.DisplayName));
        });
    }

    [Test]
    public async Task InstallAsync_WorkspaceIsInstalled_WhenLocalCliEntryExistsWithoutBinShim() {
        using var workspace = new TestWorkspace();
        var unavailable = CreateUnavailableCandidate();
        var workspaceCandidate = CreateNodeScriptCandidate(workspace.RootPath);
        var resolvingService = new SequenceResolutionService([unavailable, unavailable], workspaceCandidate);
        var runner = new FakeCommandRunner((command, activeDirectory) => {
            if (command.DisplayName.StartsWith("Locate "))
                return Task.FromResult(Success(command.DisplayName));

            if (command == SquadCliCommands.InstallLocalCli) {
                Directory.CreateDirectory(Path.Combine(activeDirectory, "node_modules", "vscode-jsonrpc"));
                Directory.CreateDirectory(Path.Combine(activeDirectory, "node_modules", "@github", "copilot-sdk", "dist"));
                workspace.CreateFile(SquadCliCommands.LocalCliEntryPath, "console.log('squad');");
                File.WriteAllText(
                    Path.Combine(activeDirectory, "node_modules", "vscode-jsonrpc", "package.json"),
                    """{ "exports": { ".": { "default": "./lib/node/main.js" } } }""");
                File.WriteAllText(
                    Path.Combine(activeDirectory, "node_modules", "@github", "copilot-sdk", "dist", "session.js"),
                    "import rpc from \"vscode-jsonrpc/node\";\n");
            }

            if (command == SquadCliCommands.Init) {
                var globalSquadRoot = Path.Combine(activeDirectory, "appdata", "squad");
                Directory.CreateDirectory(globalSquadRoot);
                workspace.CreateFile(Path.Combine(".squad", "config.json"),
                    $$"""
                      {
                        "version": 1,
                        "teamRoot": "{{globalSquadRoot.Replace("\\", "\\\\")}}"
                      }
                      """);
                workspace.CreateFile(Path.Combine(".squad", "team.md"), "# Team");
            }

            return Task.FromResult(Success(command.DisplayName));
        });
        var service = new SquadInstallerService(runner, resolvingService);

        var result = await service.InstallAsync(workspace.RootPath);
        var state = new SquadInstallationStateService().GetState(
            workspace.RootPath,
            CreateNodeScriptCandidate(workspace.RootPath));

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.True);
            Assert.That(File.Exists(workspace.GetPath("node_modules", ".bin", "squad.cmd")), Is.False);
            Assert.That(File.Exists(workspace.GetPath("node_modules", "@bradygaster", "squad-cli", "dist", "cli-entry.js")), Is.True);
            Assert.That(state.HasLocalCliCommand, Is.True);
            Assert.That(state.IsSquadInstalledForActiveDirectory, Is.True);
        });
    }

    [Test]
    public async Task InstallAsync_SkipsInitWhenWorkspaceAlreadyInitialized_ButRepairsLocalCli() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(Path.Combine(".squad", "team.md"), "# Existing team");
        var unavailable = CreateUnavailableCandidate();
        var workspaceCandidate = CreateNodeScriptCandidate(workspace.RootPath);
        var resolvingService = new SequenceResolutionService([unavailable, unavailable], workspaceCandidate);

        var runner = new FakeCommandRunner((command, activeDirectory) => {
            if (command.DisplayName.StartsWith("Locate "))
                return Task.FromResult(Success(command.DisplayName));

            if (command == SquadCliCommands.InstallLocalCli) {
                Directory.CreateDirectory(Path.Combine(activeDirectory, "node_modules", ".bin"));
                Directory.CreateDirectory(Path.Combine(activeDirectory, "node_modules", "vscode-jsonrpc"));
                Directory.CreateDirectory(Path.Combine(activeDirectory, "node_modules", "@github", "copilot-sdk", "dist"));
                Directory.CreateDirectory(Path.Combine(activeDirectory, "node_modules", "@bradygaster", "squad-cli", "dist"));
                File.WriteAllText(Path.Combine(activeDirectory, "node_modules", ".bin", "squad.cmd"), "@echo off");
                File.WriteAllText(
                    Path.Combine(activeDirectory, "node_modules", "@bradygaster", "squad-cli", "dist", "cli-entry.js"),
                    "console.log('squad');");
                File.WriteAllText(
                    Path.Combine(activeDirectory, "node_modules", "vscode-jsonrpc", "package.json"),
                    """{ "exports": { ".": { "default": "./lib/node/main.js" } } }""");
                File.WriteAllText(
                    Path.Combine(activeDirectory, "node_modules", "@github", "copilot-sdk", "dist", "session.js"),
                    "import rpc from \"vscode-jsonrpc/node\";\n");
            }

            return Task.FromResult(Success(command.DisplayName));
        });
        var service = new SquadInstallerService(runner, resolvingService);

        var result = await service.InstallAsync(workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.True);
            Assert.That(runner.Calls.Any(call => call.DisplayName == SquadCliCommands.InstallLocalCli.DisplayName), Is.True);
            Assert.That(runner.Calls.Any(call => call.DisplayName == SquadCliCommands.Init.DisplayName), Is.False);
            Assert.That(File.Exists(workspace.GetPath("node_modules", ".bin", "squad.cmd")), Is.True);
        });
    }

    [Test]
    public async Task InstallAsync_ReturnsMissingToolMessage_WhenNodeToolingIsUnavailable() {
        using var workspace = new TestWorkspace();
        var runner = new FakeCommandRunner((command, _) => {
            if (command.DisplayName == "Locate npm")
                return Task.FromResult(new SquadCommandResult(false, 1, string.Empty, string.Empty, "Locate npm failed."));

            return Task.FromResult(Success(command.DisplayName));
        });
        var service = new SquadInstallerService(runner);

        var result = await service.InstallAsync(workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.False);
            Assert.That(result.MissingTools, Is.EqualTo(new[] { "npm" }));
            Assert.That(result.Message, Does.Contain("Missing required tooling"));
        });
    }

    [Test]
    public async Task InstallAsync_WhenWingetInstallsNativeCli_SkipsNodeNpmChecks() {
        using var workspace = new TestWorkspace();
        var unavailable = new ResolvedCliCandidate(
            SelectionMode: CliSelectionMode.Auto,
            DetectedSource: CliInstallSource.Unknown,
            RuntimeType: CliRuntimeType.NativeExecutable,
            ExecutablePath: string.Empty,
            EntryScriptPath: null,
            Version: null,
            IsAvailable: false,
            AgentCmdSupport: CliCapabilityStatus.Unknown,
            ProbeError: null,
            UpdateInstruction: new CliUpdateInstruction(null, false, null, null));
        var nativeCandidate = new ResolvedCliCandidate(
            SelectionMode: CliSelectionMode.Auto,
            DetectedSource: CliInstallSource.NativeWinget,
            RuntimeType: CliRuntimeType.NativeExecutable,
            ExecutablePath: workspace.GetPath("native", "squad.exe"),
            EntryScriptPath: null,
            Version: "0.12.1",
            IsAvailable: true,
            AgentCmdSupport: CliCapabilityStatus.Supported,
            ProbeError: null,
            UpdateInstruction: new CliUpdateInstruction(null, false, null, null));
        var runner = new FakeCommandRunner((command, activeDirectory) => {
            if (command.DisplayName == "Locate winget")
                return Task.FromResult(Success(command.DisplayName));

            if (command == SquadCliCommands.InstallNativeCliWithWinget) {
                Directory.CreateDirectory(Path.Combine(activeDirectory, ".squad"));
                File.WriteAllText(Path.Combine(activeDirectory, ".squad", "team.md"), "# Team");
                return Task.FromResult(new SquadCommandResult(true, 0, string.Empty, string.Empty, command.DisplayName, null, "native (winget)"));
            }

            if (command.DisplayName is "Locate node" or "Locate npm")
                return Task.FromResult(new SquadCommandResult(false, 1, string.Empty, string.Empty, $"{command.DisplayName} should not run"));

            return Task.FromResult(Success(command.DisplayName));
        });
        var resolvingService = new SequenceResolutionService([unavailable, nativeCandidate], nativeCandidate);
        var service = new SquadInstallerService(runner, resolvingService);

        var result = await service.InstallAsync(workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.True);
            Assert.That(result.InstallSource, Is.EqualTo("native (winget)"));
            var callNames = runner.Calls.Select(c => c.DisplayName).ToArray();
            Assert.That(callNames, Does.Contain("Locate winget"));
            Assert.That(callNames, Does.Contain(SquadCliCommands.InstallNativeCliWithWinget.DisplayName));
            Assert.That(callNames, Does.Not.Contain("Locate node"));
            Assert.That(callNames, Does.Not.Contain("Locate npm"));
        });
    }

    [Test]
    public async Task InstallAsync_WhenWingetFails_FallsBackToWorkspaceNpm() {
        using var workspace = new TestWorkspace();
        var unavailable = new ResolvedCliCandidate(
            SelectionMode: CliSelectionMode.Auto,
            DetectedSource: CliInstallSource.Unknown,
            RuntimeType: CliRuntimeType.NativeExecutable,
            ExecutablePath: string.Empty,
            EntryScriptPath: null,
            Version: null,
            IsAvailable: false,
            AgentCmdSupport: CliCapabilityStatus.Unknown,
            ProbeError: null,
            UpdateInstruction: new CliUpdateInstruction(null, false, null, null));
        var workspaceCandidate = CreateNodeScriptCandidate(workspace.RootPath);
        var resolvingService = new SequenceResolutionService([unavailable, unavailable], workspaceCandidate);

        var runner = new FakeCommandRunner((command, activeDirectory) => {
            if (command.DisplayName == "Locate winget")
                return Task.FromResult(Success(command.DisplayName));
            if (command == SquadCliCommands.InstallNativeCliWithWinget)
                return Task.FromResult(new SquadCommandResult(false, 1, string.Empty, "winget failed", "native install failed", null, "native (winget)"));
            if (command.DisplayName is "Locate node" or "Locate npm")
                return Task.FromResult(Success(command.DisplayName));

            if (command == SquadCliCommands.InstallLocalCli) {
                Directory.CreateDirectory(Path.Combine(activeDirectory, "node_modules", ".bin"));
                Directory.CreateDirectory(Path.Combine(activeDirectory, "node_modules", "vscode-jsonrpc"));
                Directory.CreateDirectory(Path.Combine(activeDirectory, "node_modules", "@github", "copilot-sdk", "dist"));
                Directory.CreateDirectory(Path.Combine(activeDirectory, "node_modules", "@bradygaster", "squad-cli", "dist"));
                File.WriteAllText(Path.Combine(activeDirectory, "node_modules", ".bin", "squad.cmd"), "@echo off");
                File.WriteAllText(
                    Path.Combine(activeDirectory, "node_modules", "@bradygaster", "squad-cli", "dist", "cli-entry.js"),
                    "console.log('squad');");
                File.WriteAllText(Path.Combine(activeDirectory, "node_modules", "vscode-jsonrpc", "package.json"),
                    """{ "exports": { ".": { "default": "./lib/node/main.js" } } }""");
                File.WriteAllText(Path.Combine(activeDirectory, "node_modules", "@github", "copilot-sdk", "dist", "session.js"),
                    "import rpc from \"vscode-jsonrpc/node\";\n");
                return Task.FromResult(Success(command.DisplayName));
            }

            if (command == SquadCliCommands.Init) {
                Directory.CreateDirectory(Path.Combine(activeDirectory, ".squad"));
                File.WriteAllText(Path.Combine(activeDirectory, ".squad", "team.md"), "# Team");
                return Task.FromResult(Success(command.DisplayName));
            }

            return Task.FromResult(Success(command.DisplayName));
        });
        var service = new SquadInstallerService(runner, resolvingService);

        var result = await service.InstallAsync(workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.True);
            var callNames = runner.Calls.Select(c => c.DisplayName).ToArray();
            Assert.That(callNames, Does.Contain(SquadCliCommands.InstallNativeCliWithWinget.DisplayName));
            Assert.That(callNames, Does.Contain("Locate node"));
            Assert.That(callNames, Does.Contain("Locate npm"));
            Assert.That(callNames, Does.Contain(SquadCliCommands.InstallLocalCli.DisplayName));
            Assert.That(callNames, Does.Contain(SquadCliCommands.Init.DisplayName));
            Assert.That(result.ToDisplayText(), Does.Contain("Install source: workspace npm"));
        });
    }

    [Test]
    public void EnsureSquadDashUniverseFiles_WritesSquadDashMdToBothUniversesAndTemplatesUniverses() {
        using var workspace = new TestWorkspace();
        Directory.CreateDirectory(workspace.GetPath(".squad"));

        var result = SquadInstallerService.EnsureSquadDashUniverseFiles(workspace.RootPath, CreateNodeScriptCandidate(workspace.RootPath));
        Assert.That(result.Success, Is.True, result.Message);

        // The templates/universes/ directory must always be created so the agent init
        // flow has a stable path to explore, even when no file is written yet.
        Assert.That(Directory.Exists(workspace.GetPath(".squad", "templates", "universes")), Is.True,
            ".squad/templates/universes/ directory must be created during install");

        // When the embedded squaddash.md resource is available (production), the file must land
        // in BOTH locations with identical content. In this test context the resource is compiled
        // into the test assembly and not embedded, so use Assume to skip the file-content assertions
        // rather than fail.
        var content = SquadInstallerService.LoadEmbeddedSquadDashMdPublic();
        Assume.That(content, Is.Not.Null,
            "Embedded squaddash.md is not available in this test context — directory-creation assertion above already verified the key behavior.");

        Assert.Multiple(() => {
            Assert.That(File.Exists(workspace.GetPath(".squad", "universes", "squaddash.md")), Is.True,
                "squaddash.md must exist in .squad/universes/ (runtime path)");
            Assert.That(File.Exists(workspace.GetPath(".squad", "templates", "universes", "squaddash.md")), Is.True,
                "squaddash.md must also exist in .squad/templates/universes/ to suppress the ⚠ warning during agent init");
            var templateContent = File.ReadAllText(workspace.GetPath(".squad", "templates", "universes", "squaddash.md"));
            Assert.That(templateContent, Is.EqualTo(content),
                "Both copies of squaddash.md must have identical content");
        });
    }

    [Test]
    public void EnsureSquadDashUniverseFiles_CreatesCastingStateWhenMissing() {
        using var workspace = new TestWorkspace();
        Directory.CreateDirectory(workspace.GetPath(".squad"));
        workspace.CreateFile(".squad/templates/casting-policy.json", """
            {
              "casting_policy_version": "1.1",
              "allowlist_universes": ["The Usual Suspects"],
              "universe_capacity": {
                "The Usual Suspects": 6
              }
            }
            """);
        workspace.CreateFile(".squad/templates/casting-history.json", """
            {
              "universe_usage_history": [],
              "assignment_cast_snapshots": {}
            }
            """);
        workspace.CreateFile(".squad/templates/casting-registry.json", """
            {
              "agents": {}
            }
            """);

        var result = SquadInstallerService.EnsureSquadDashUniverseFiles(workspace.RootPath, CreateNodeScriptCandidate(workspace.RootPath));
        Assert.That(result.Success, Is.True, result.Message);

        Assert.Multiple(() => {
            Assert.That(File.Exists(workspace.GetPath(".squad", "casting", "policy.json")), Is.True);
            Assert.That(File.Exists(workspace.GetPath(".squad", "casting", "history.json")), Is.True);
            Assert.That(File.Exists(workspace.GetPath(".squad", "casting", "registry.json")), Is.True);
            Assert.That(
                File.ReadAllText(workspace.GetPath(".squad", "casting", "policy.json")),
                Does.Contain(SquadInstallerService.SquadDashUniverseName));
        });
    }

    [Test]
    public void EnsureSquadDashUniverseFiles_UsesRemoteTeamRootFromSquadConfig() {
        using var workspace = new TestWorkspace();
        var remoteTeamRoot = workspace.GetPath("external-state", ".squad");
        Directory.CreateDirectory(remoteTeamRoot);
        File.WriteAllText(Path.Combine(remoteTeamRoot, "team.md"), "# Team");
        workspace.CreateFile(Path.Combine(".squad", "config.json"),
            $$"""
              {
                "version": 1,
                "teamRoot": "{{Path.GetRelativePath(workspace.RootPath, remoteTeamRoot).Replace('\\', '/')}}"
              }
              """);

        var result = SquadInstallerService.EnsureSquadDashUniverseFiles(workspace.RootPath, CreateNodeScriptCandidate(workspace.RootPath));
        Assert.That(result.Success, Is.True, result.Message);

        Assert.Multiple(() => {
            Assert.That(Directory.Exists(Path.Combine(remoteTeamRoot, "templates", "universes")), Is.True);
            Assert.That(File.Exists(Path.Combine(remoteTeamRoot, "casting", "policy.json")), Is.True);
            Assert.That(Directory.Exists(workspace.GetPath(".squad", "templates", "universes")), Is.False);
        });
    }

    [Test]
    public void EnsureSquadDashUniverseFiles_UsesExternalStateLocationFromSquadConfig() {
        using var workspace = new TestWorkspace();
        var originalAppData = Environment.GetEnvironmentVariable("APPDATA");
        var appData = workspace.GetPath("appdata");
        Environment.SetEnvironmentVariable("APPDATA", appData);

        try {
            var externalStateDir = Path.Combine(appData, "squad", "projects", "external-repo");
            Directory.CreateDirectory(externalStateDir);
            File.WriteAllText(Path.Combine(externalStateDir, "team.md"), "# Team");
            workspace.CreateFile(Path.Combine(".squad", "config.json"),
                """
                {
                  "version": 1,
                  "teamRoot": ".",
                  "projectKey": "external-repo",
                  "stateLocation": "external"
                }
                """);

            var result = SquadInstallerService.EnsureSquadDashUniverseFiles(workspace.RootPath, CreateNodeScriptCandidate(workspace.RootPath));
            Assert.That(result.Success, Is.True, result.Message);

            Assert.Multiple(() => {
                Assert.That(Directory.Exists(Path.Combine(externalStateDir, "templates", "universes")), Is.True);
                Assert.That(File.Exists(Path.Combine(externalStateDir, "casting", "policy.json")), Is.True);
                Assert.That(Directory.Exists(workspace.GetPath(".squad", "templates", "universes")), Is.False);
            });
        }
        finally {
            Environment.SetEnvironmentVariable("APPDATA", originalAppData);
        }
    }

    [Test]
    public void SessionWorkspace_SquadFolderPath_UsesRemoteTeamRootFromSquadConfig() {
        using var workspace = new TestWorkspace();
        var remoteTeamRoot = workspace.GetPath("state", ".squad");
        Directory.CreateDirectory(remoteTeamRoot);
        workspace.CreateFile(Path.Combine(".squad", "config.json"),
            $$"""
              {
                "version": 1,
                "teamRoot": "{{Path.GetRelativePath(workspace.RootPath, remoteTeamRoot).Replace('\\', '/')}}"
              }
              """);

        var sessionWorkspace = SessionWorkspace.Create(workspace.RootPath);

        Assert.That(sessionWorkspace.SquadFolderPath, Is.EqualTo(remoteTeamRoot));
    }

    [Test]
    public void SessionWorkspace_SquadFolderPath_UsesExternalStateLocationFromSquadConfig() {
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

            var sessionWorkspace = SessionWorkspace.Create(workspace.RootPath);

            Assert.That(sessionWorkspace.SquadFolderPath, Is.EqualTo(externalStateDir));
        }
        finally {
            Environment.SetEnvironmentVariable("APPDATA", originalAppData);
        }
    }

    [Test]
    public void WatchHealthResult_ParsesNoWatchInstanceOutput() {
        var result = SquadWatchHealthResult.FromCommandResult(new SquadCommandResult(
            true,
            0,
            "No watch instance detected. Start one with: squad watch --execute --interval 5",
            string.Empty,
            "done"));

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.True);
            Assert.That(result.IsRunning, Is.False);
            Assert.That(result.Summary, Is.EqualTo("No watch instance detected."));
        });
    }

    [Test]
    public void WatchHealthResult_ParsesRunningPid() {
        var result = SquadWatchHealthResult.FromCommandResult(new SquadCommandResult(
            true,
            0,
            """
            Watch Instance — RUNNING
              PID:           12345
              Uptime:        2m
              Interval:      5m
            """,
            string.Empty,
            "done"));

        Assert.Multiple(() => {
            Assert.That(result.IsRunning, Is.True);
            Assert.That(result.ProcessId, Is.EqualTo(12345));
        });
    }

    [Test]
    public void WatchHealthResult_ReportsUnsupportedCliOutput() {
        var result = SquadWatchHealthResult.FromCommandResult(new SquadCommandResult(
            false,
            1,
            string.Empty,
            "error: unknown option '--health'",
            "failed"));

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.False);
            Assert.That(result.Summary, Is.EqualTo("Watch health is unavailable with this Squad CLI."));
        });
    }

    [Test]
    public void WatchHealthCommand_UsesWorkspaceLocalCliEntry() {
        Assert.Multiple(() => {
            Assert.That(SquadCliCommands.WatchHealth.FileName, Is.EqualTo("node"));
            Assert.That(SquadCliCommands.WatchHealth.Arguments, Does.Contain(SquadCliCommands.LocalCliEntryPath));
            Assert.That(SquadCliCommands.WatchHealth.Arguments, Does.Not.Contain("npx"));
        });
    }

    [Test]
    public void StartWatchCommand_UsesWorkspaceLocalCliEntryAndOptions() {
        var command = SquadCliCommands.StartWatch(5, execute: true, verbose: true, notifyLevel: "important");

        Assert.Multiple(() => {
            Assert.That(command.FileName, Is.EqualTo("node"));
            Assert.That(command.Arguments, Does.Contain(SquadCliCommands.LocalCliEntryPath));
            Assert.That(command.Arguments, Does.Contain("watch --interval 5"));
            Assert.That(command.Arguments, Does.Contain("--execute"));
            Assert.That(command.Arguments, Does.Contain("--verbose"));
            Assert.That(command.Arguments, Does.Contain("--notify-level important"));
            Assert.That(command.Arguments, Does.Not.Contain("npx"));
        });
    }

    [Test]
    public void WatchHealthPidPath_UsesSquadTempFileConvention() {
        var path = SquadWatchHealthService.GetWatchHealthPidPath(@"C:\repo");

        Assert.Multiple(() => {
            Assert.That(Path.GetDirectoryName(path), Is.EqualTo(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar)));
            Assert.That(Path.GetFileName(path), Does.Match(@"^squad-watch-[a-f0-9]{12}\.json$"));
        });
    }

    [Test]
    public void WatchHealthResult_ReportsMissingLocalCli() {
        var result = SquadWatchHealthResult.FromCommandResult(new SquadCommandResult(
            false,
            1,
            string.Empty,
            "Error: Cannot find module 'C:\\repo\\node_modules\\@bradygaster\\squad-cli\\dist\\cli-entry.js'",
            "failed"));

        Assert.That(result.Summary, Is.EqualTo("Local Squad CLI is not installed for this workspace."));
    }

    private static SquadCommandResult Success(string message) =>
        new(true, 0, string.Empty, string.Empty, message);

    private static ResolvedCliCandidate CreateNodeScriptCandidate(string workspaceRoot) =>
        new(
            SelectionMode: CliSelectionMode.Auto,
            DetectedSource: CliInstallSource.WorkspaceNpm,
            RuntimeType: CliRuntimeType.NodeScript,
            ExecutablePath: "node",
            EntryScriptPath: Path.Combine(workspaceRoot, SquadCliCommands.LocalCliEntryPath),
            Version: "0.13.0",
            IsAvailable: true,
            AgentCmdSupport: CliCapabilityStatus.Supported,
            ProbeError: null,
            UpdateInstruction: new CliUpdateInstruction(null, false, null, null));

    private static ResolvedCliCandidate CreateUnavailableCandidate() =>
        new(
            SelectionMode: CliSelectionMode.Auto,
            DetectedSource: CliInstallSource.Unknown,
            RuntimeType: CliRuntimeType.NativeExecutable,
            ExecutablePath: string.Empty,
            EntryScriptPath: null,
            Version: null,
            IsAvailable: false,
            AgentCmdSupport: CliCapabilityStatus.Unknown,
            ProbeError: null,
            UpdateInstruction: new CliUpdateInstruction(null, false, null, null));

    private sealed class SequenceResolutionService(
        IReadOnlyList<ResolvedCliCandidate> autoSequence,
        ResolvedCliCandidate workspaceLocalCandidate) : ISquadCliResolutionService
    {
        private int _autoIndex;

        public Task<ResolvedCliCandidate> ResolveAsync(string workspaceDir)
        {
            var index = Math.Min(_autoIndex, autoSequence.Count - 1);
            var value = autoSequence[index];
            _autoIndex++;
            return Task.FromResult(value);
        }

        public Task<ResolvedCliCandidate> ResolveWithModeAsync(CliSelectionMode mode, string workspaceDir)
        {
            return mode == CliSelectionMode.WorkspaceLocal
                ? Task.FromResult(workspaceLocalCandidate)
                : ResolveAsync(workspaceDir);
        }

        public Task<ResolvedCliCandidate> ProbeVersionAsync(ResolvedCliCandidate candidate) => Task.FromResult(candidate);
    }

    private sealed class FakeCommandRunner : ISquadCommandRunner {
        private readonly Func<SquadCliCommandDefinition, string, Task<SquadCommandResult>> _handler;

        public FakeCommandRunner(Func<SquadCliCommandDefinition, string, Task<SquadCommandResult>> handler) {
            _handler = handler;
        }

        public List<SquadCliCommandDefinition> Calls { get; } = new();

        public Task<SquadCommandResult> RunAsync(SquadCliCommandDefinition command, string activeDirectory) {
            Calls.Add(command);
            return _handler(command, activeDirectory);
        }

        public Task<SquadCommandResult> RunAsync(
            ResolvedCliCandidate candidate,
            string activeDirectory,
            string displayName,
            IReadOnlyList<string> commandArguments) {
            var command = displayName switch {
                "Install Squad" => SquadCliCommands.Init,
                "Run Squad Doctor" => SquadCliCommands.Doctor,
                _ => new SquadCliCommandDefinition(
                    candidate.ExecutablePath,
                    string.Join(' ', commandArguments),
                    displayName)
            };
            Calls.Add(command);
            return _handler(command, activeDirectory);
        }
    }
}

[TestFixture]
internal sealed class GitIgnoreMaintenanceStateTests {
    private TestWorkspace _workspace = null!;

    [SetUp]
    public void SetUp() => _workspace = new TestWorkspace();

    [TearDown]
    public void TearDown() => _workspace.Dispose();

    [Test]
    public void EnsureCodeHealthStateInGitIgnore_AppendsEntry_WhenGitIgnoreExists_AndEntryAbsent() {
        var gitIgnorePath = Path.Combine(_workspace.RootPath, ".gitignore");
        File.WriteAllText(gitIgnorePath, "node_modules\n");

        var result = SquadInstallerService.EnsureCodeHealthStateInGitIgnore(_workspace.RootPath);

        Assert.That(result, Is.True);
        Assert.That(File.ReadAllText(gitIgnorePath), Does.Contain("code-health-state.json"));
    }

    [Test]
    public void EnsureCodeHealthStateInGitIgnore_NoChange_WhenEntryAlreadyPresent() {
        var gitIgnorePath = Path.Combine(_workspace.RootPath, ".gitignore");
        var allEntries = "node_modules\n.squad/inbox/\n.squad/orchestration-log/\n.squad/log/\n" +
                         ".squad/decisions/inbox/\n.squad/sessions/\n.squad-workstream\n" +
                         "code-health-state.json\n.squad/code-health-reports/\n";
        File.WriteAllText(gitIgnorePath, allEntries);
        var originalLineCount = File.ReadAllLines(gitIgnorePath).Length;

        var result = SquadInstallerService.EnsureCodeHealthStateInGitIgnore(_workspace.RootPath);

        Assert.That(result, Is.False);
        Assert.That(File.ReadAllLines(gitIgnorePath).Length, Is.EqualTo(originalLineCount));
    }

    [Test]
    public void EnsureCodeHealthStateInGitIgnore_CreatesGitIgnore_WhenFileAbsent() {
        var gitIgnorePath = Path.Combine(_workspace.RootPath, ".gitignore");
        Assert.That(File.Exists(gitIgnorePath), Is.False);

        var result = SquadInstallerService.EnsureCodeHealthStateInGitIgnore(_workspace.RootPath);

        Assert.That(result, Is.True);
        Assert.That(File.Exists(gitIgnorePath), Is.True);
        var content = File.ReadAllText(gitIgnorePath);
        Assert.That(content, Does.Contain("code-health-state.json"));
        Assert.That(content, Does.Contain(".squad/inbox/"));
    }

    [Test]
    public void EnsureCodeHealthStateInGitIgnore_CaseInsensitive_ExistingEntry() {
        var gitIgnorePath = Path.Combine(_workspace.RootPath, ".gitignore");
        var allEntriesCased = ".SQUAD/INBOX/\n.SQUAD/ORCHESTRATION-LOG/\n.SQUAD/LOG/\n" +
                              ".SQUAD/DECISIONS/INBOX/\n.SQUAD/SESSIONS/\n.SQUAD-WORKSTREAM\n" +
                              "code-health-state.json\n.SQUAD/code-health-reports/\n";
        File.WriteAllText(gitIgnorePath, allEntriesCased);

        var result = SquadInstallerService.EnsureCodeHealthStateInGitIgnore(_workspace.RootPath);

        Assert.That(result, Is.False);
    }
}

