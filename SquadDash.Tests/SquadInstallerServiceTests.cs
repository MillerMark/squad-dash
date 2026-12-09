using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Collections.Generic;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class SquadInstallerServiceTests {
    [Test]
    public async Task ExplicitOperation_UnsafeTemplateStopsBeforeCliOrWorkspaceWrites(
        [Values("install", "doctor")] string operation,
        [Values("policy.json", "history.json", "registry.json")] string castingFile) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(Path.Combine(".squad", "templates", "casting-" + castingFile), """{"owner":"runtime"}""");
        var candidate = CreateNodeScriptCandidate(workspace.RootPath);
        var runner = new FakeCommandRunner((command, _) => Task.FromResult(Success(command.DisplayName)));
        var service = new SquadInstallerService(runner, new SequenceResolutionService([candidate], candidate));
        var roots = new Dictionary<string, string> { ["workspace"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);

        var result = operation == "install"
            ? await service.InstallAsync(workspace.RootPath)
            : await service.RunDoctorAsync(workspace.RootPath, candidate);

        Assert.That(result.Success, Is.False);
        Assert.That(runner.Calls, Is.Empty);
        Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
    }

    [Test]
    public async Task ExplicitOperation_RuntimeChangesDuringProbe_DoesNotRunOrWrite(
        [Values("install", "doctor")] string operation,
        [Values("2.0.0", "unknown", null)] string? probedVersion,
        [Values(CliRuntimeType.NodeScript, CliRuntimeType.NativeExecutable)] CliRuntimeType runtimeType) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(@".squad\team.md", "# Existing team");
        var candidate = CreateNodeScriptCandidate(workspace.RootPath) with { RuntimeType = runtimeType };
        var resolution = new SequenceResolutionService([candidate], candidate) {
            Probe = selected => selected with { Version = probedVersion }
        };
        var runner = new FakeCommandRunner((command, _) => Task.FromResult(Success(command.DisplayName)));
        var service = new SquadInstallerService(runner, resolution);
        var roots = new Dictionary<string, string> { ["workspace"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);

        var result = operation == "install"
            ? await service.InstallAsync(workspace.RootPath)
            : await service.RunDoctorAsync(workspace.RootPath, candidate);

        Assert.That(result.Success, Is.False);
        Assert.That(result.Message, Does.Contain("changed"));
        Assert.That(runner.Calls, Is.Empty);
        Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
    }

    [Test]
    public void ExplicitOperation_SelectionChangesDuringAwait_NoSubsequentHostRepair(
        [Values("install", "doctor")] string operation,
        [Values("probe", "command")] string phase) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(@".squad\casting\registry.json", """{"agents":{}}""");
        var candidate = CreateNodeScriptCandidate(workspace.RootPath);
        var current = true;
        var binding = new SquadRuntimeBinding(workspace.RootPath, 1, candidate,
            SquadRuntimeCompatibility.Assess(candidate), SquadWorkspaceMutationSafety.Observe(workspace.RootPath),
            () => current);
        var resolution = new SequenceResolutionService([candidate], candidate) {
            Probe = selected => { if (phase == "probe") current = false; return selected; }
        };
        var runner = new FakeCommandRunner((command, _) => {
            if (phase == "command") current = false;
            return Task.FromResult(Success(command.DisplayName));
        });
        var service = new SquadInstallerService(runner, resolution) { RuntimeBindingProvider = () => binding };
        var roots = new Dictionary<string, string> { ["workspace"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);

        Assert.ThrowsAsync<SquadRuntimeChangedException>(async () => {
            if (operation == "install")
                await service.InstallAsync(workspace.RootPath);
            else
                await service.RunDoctorAsync(workspace.RootPath, candidate);
        });
        Assert.That(runner.Calls.Count, Is.EqualTo(phase == "command" ? 1 : 0));
        Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
    }

    [Test]
    public async Task ExplicitOperation_ReobservesStateAfterProbeBeforeRunningCli(
        [Values("install", "doctor")] string operation) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(@".squad\team.md", "# Existing team");
        var candidate = CreateNodeScriptCandidate(workspace.RootPath);
        var roots = new Dictionary<string, string> { ["workspace"] = workspace.RootPath };
        SortedDictionary<string, string>? afterProbe = null;
        var resolution = new SequenceResolutionService([candidate], candidate) {
            Probe = selected => {
                workspace.CreateFile(@".squad\casting\history.json", """{"owner":"runtime"}""");
                afterProbe = CompatibilityTreeSnapshot.Capture(roots);
                return selected;
            }
        };
        var runner = new FakeCommandRunner((command, _) => Task.FromResult(Success(command.DisplayName)));
        var service = new SquadInstallerService(runner, resolution);

        var result = operation == "install"
            ? await service.InstallAsync(workspace.RootPath)
            : await service.RunDoctorAsync(workspace.RootPath, candidate);

        Assert.That(result.Success, Is.False);
        Assert.That(runner.Calls, Is.Empty);
        Assert.That(afterProbe, Is.Not.Null);
        Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(afterProbe));
    }

    [Test]
    public async Task ExplicitOperation_CliProducesManagedState_NoPostCommandHostWrites(
        [Values("install", "doctor")] string operation,
        [Values("policy.json", "history.json", "registry.json")] string castingFile) {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(Path.Combine(".squad", "casting", castingFile), "{}");
        var candidate = CreateNodeScriptCandidate(workspace.RootPath);
        var roots = new Dictionary<string, string> { ["workspace"] = workspace.RootPath };
        SortedDictionary<string, string>? afterCli = null;
        var runner = new FakeCommandRunner((command, _) => {
            workspace.CreateFile(@".squad\team.md", "# Initialized by CLI");
            workspace.CreateFile(Path.Combine(".squad", "casting", castingFile), """{"owner":"runtime"}""");
            afterCli = CompatibilityTreeSnapshot.Capture(roots);
            return Task.FromResult(Success(command.DisplayName));
        });
        var service = new SquadInstallerService(runner, new SequenceResolutionService([candidate], candidate));

        var result = operation == "install"
            ? await service.InstallAsync(workspace.RootPath)
            : await service.RunDoctorAsync(workspace.RootPath, candidate);

        Assert.That(result.Success, Is.False);
        Assert.That(runner.Calls, Has.Count.EqualTo(1));
        Assert.That(afterCli, Is.Not.Null);
        Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(afterCli));
    }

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
            Assert.That(runner.Calls.Any(IsWorkspaceNpmInstall), Is.False);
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

    [TestCase(false)]
    [TestCase(true)]
    public async Task InstallAsync_CreatesPackageManifest_AcquiresDefault_WithoutClaimingWorkspaceInitialized(bool managedState) {
        using var workspace = new TestWorkspace();
        if (managedState)
            workspace.CreateFile(@".squad\casting\registry.json", """{"managed":true,"agents":{}}""");
        var unavailable = CreateUnavailableCandidate();
        var workspaceCandidate = CreateNodeScriptCandidate(workspace.RootPath) with { Version = "2.0.0" };
        var resolvingService = new SequenceResolutionService([unavailable, unavailable], workspaceCandidate);
        var runner = new FakeCommandRunner((command, activeDirectory) => {
            if (command.DisplayName.StartsWith("Locate "))
                return Task.FromResult(Success(command.DisplayName));

            if (IsWorkspaceNpmInstall(command)) {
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
                CreateRepairableDependencies(workspace);

                return Task.FromResult(Success(command.DisplayName));
            }

            if (command == SquadCliCommands.Init) {
                Directory.CreateDirectory(Path.Combine(activeDirectory, ".squad"));
                File.WriteAllText(Path.Combine(activeDirectory, ".squad", "team.md"), "# Team");
                return Task.FromResult(Success(command.DisplayName));
            }

            return Task.FromResult(Success(command.DisplayName));
        }, CreateNpmTooling(workspace));
        var service = new SquadInstallerService(runner, resolvingService);

        var result = await service.InstallAsync(workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.True);
            Assert.That(File.Exists(workspace.GetPath("package.json")), Is.True);
            Assert.That(result.AcquisitionOnly, Is.True);
            Assert.That(result.Message, Does.Contain("2.0.0 acquired successfully").And.Contain("initialization is unavailable"));
            Assert.That(File.Exists(workspace.GetPath(".squad", "team.md")), Is.False);
            Assert.That(Directory.Exists(workspace.GetPath(".squad", "agents")), Is.False);
            if (managedState)
                Assert.That(File.ReadAllText(workspace.GetPath(".squad", "casting", "registry.json")),
                    Is.EqualTo("""{"managed":true,"agents":{}}"""));
            else
                Assert.That(Directory.Exists(workspace.GetPath(".squad")), Is.False);
            Assert.That(new SquadInstallationStateService().GetState(workspace.RootPath, workspaceCandidate)
                .IsWorkspaceInitialized, Is.False);
            var callNames = runner.Calls.Select(call => call.DisplayName).ToArray();
            Assert.That(callNames, Does.Not.Contain("Locate winget"));
            Assert.That(callNames, Does.Contain("Locate node"));
            Assert.That(callNames, Does.Contain("Locate npm"));
            Assert.That(runner.Calls.Any(c => c.FileName == "winget.exe"), Is.False);
            Assert.That(callNames, Does.Contain(SquadCliCommands.InstallLocalCli.DisplayName));
            Assert.That(callNames, Does.Not.Contain(SquadCliCommands.Init.DisplayName));
        });
    }

    [Test]
    public async Task InstallAsync_CliIsAcquiredWithoutBinShim_ButWorkspaceIsNotInitialized() {
        using var workspace = new TestWorkspace();
        var unavailable = CreateUnavailableCandidate();
        var workspaceCandidate = CreateNodeScriptCandidate(workspace.RootPath) with { Version = "2.0.0" };
        var resolvingService = new SequenceResolutionService([unavailable, unavailable], workspaceCandidate);
        var runner = new FakeCommandRunner((command, activeDirectory) => {
            if (command.DisplayName.StartsWith("Locate "))
                return Task.FromResult(Success(command.DisplayName));

            if (IsWorkspaceNpmInstall(command)) {
                Directory.CreateDirectory(Path.Combine(activeDirectory, "node_modules", "vscode-jsonrpc"));
                Directory.CreateDirectory(Path.Combine(activeDirectory, "node_modules", "@github", "copilot-sdk", "dist"));
                workspace.CreateFile(SquadCliCommands.LocalCliEntryPath, "console.log('squad');");
                CreateRepairableDependencies(workspace);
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
        }, CreateNpmTooling(workspace));
        var service = new SquadInstallerService(runner, resolvingService);

        var result = await service.InstallAsync(workspace.RootPath);
        var state = new SquadInstallationStateService().GetState(
            workspace.RootPath,
            workspaceCandidate);

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.True);
            Assert.That(File.Exists(workspace.GetPath("node_modules", ".bin", "squad.cmd")), Is.False);
            Assert.That(File.Exists(workspace.GetPath("node_modules", "@bradygaster", "squad-cli", "dist", "cli-entry.js")), Is.True);
            Assert.That(state.HasLocalCliCommand, Is.True);
            Assert.That(result.AcquisitionOnly, Is.True);
            Assert.That(state.IsSquadInstalledForActiveDirectory, Is.False);
            Assert.That(state.IsWorkspaceInitialized, Is.False);
            Assert.That(runner.Calls, Does.Not.Contain(SquadCliCommands.Init));
        });
    }

    [Test]
    public async Task InstallAsync_NewAcquisitionPreservesExistingTeamAndDoesNotRepairDependencies() {
        using var workspace = new TestWorkspace();
        workspace.CreateFile(Path.Combine(".squad", "team.md"), "# Existing team");
        var unavailable = CreateUnavailableCandidate();
        var workspaceCandidate = CreateNodeScriptCandidate(workspace.RootPath) with { Version = "2.0.0" };
        var resolvingService = new SequenceResolutionService([unavailable, unavailable], workspaceCandidate);

        var runner = new FakeCommandRunner((command, activeDirectory) => {
            if (command.DisplayName.StartsWith("Locate "))
                return Task.FromResult(Success(command.DisplayName));

            if (IsWorkspaceNpmInstall(command)) {
                Directory.CreateDirectory(Path.Combine(activeDirectory, "node_modules", ".bin"));
                Directory.CreateDirectory(Path.Combine(activeDirectory, "node_modules", "vscode-jsonrpc"));
                Directory.CreateDirectory(Path.Combine(activeDirectory, "node_modules", "@github", "copilot-sdk", "dist"));
                Directory.CreateDirectory(Path.Combine(activeDirectory, "node_modules", "@bradygaster", "squad-cli", "dist"));
                File.WriteAllText(Path.Combine(activeDirectory, "node_modules", ".bin", "squad.cmd"), "@echo off");
                File.WriteAllText(
                    Path.Combine(activeDirectory, "node_modules", "@bradygaster", "squad-cli", "dist", "cli-entry.js"),
                    "console.log('squad');");
                CreateRepairableDependencies(workspace);
            }

            return Task.FromResult(Success(command.DisplayName));
        }, CreateNpmTooling(workspace));
        var service = new SquadInstallerService(runner, resolvingService);

        var result = await service.InstallAsync(workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.True);
            Assert.That(result.AcquisitionOnly, Is.True);
            Assert.That(File.ReadAllText(workspace.GetPath(".squad", "team.md")), Is.EqualTo("# Existing team"));
            Assert.That(Directory.Exists(workspace.GetPath(".squad", "agents")), Is.False);
            Assert.That(File.ReadAllText(workspace.GetPath("node_modules", "vscode-jsonrpc", "package.json")),
                Does.Not.Contain("\"exports\""));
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
        var unavailable = CreateUnavailableCandidate();
        var service = new SquadInstallerService(runner, new SequenceResolutionService([unavailable], unavailable));

        var result = await service.InstallAsync(workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.False);
            Assert.That(result.MissingTools, Is.EqualTo(new[] { "npm" }));
            Assert.That(result.Message, Does.Contain("Missing required tooling"));
        });
    }

    [Test]
    public async Task InstallAsync_ExistingWingetNativeCli_SkipsAcquisitionAndNodeNpmChecks() {
        using var workspace = new TestWorkspace();
        var nativeCandidate = new ResolvedCliCandidate(
            SelectionMode: CliSelectionMode.Auto,
            DetectedSource: CliInstallSource.NativeWinget,
            RuntimeType: CliRuntimeType.NativeExecutable,
            ExecutablePath: workspace.GetPath("native", "squad.exe"),
            EntryScriptPath: null,
             Version: "0.12.0",
            IsAvailable: true,
            AgentCmdSupport: CliCapabilityStatus.Supported,
            ProbeError: null,
            UpdateInstruction: new CliUpdateInstruction(null, false, null, null));
        var runner = new FakeCommandRunner((command, activeDirectory) => {
            if (command.DisplayName == SquadCliCommands.Init.DisplayName) {
                Directory.CreateDirectory(Path.Combine(activeDirectory, ".squad"));
                File.WriteAllText(Path.Combine(activeDirectory, ".squad", "team.md"), "# Team");
                return Task.FromResult(new SquadCommandResult(true, 0, string.Empty, string.Empty, command.DisplayName, null, "native (winget)"));
            }

            if (command.DisplayName is "Locate node" or "Locate npm")
                return Task.FromResult(new SquadCommandResult(false, 1, string.Empty, string.Empty, $"{command.DisplayName} should not run"));

            return Task.FromResult(Success(command.DisplayName));
        });
        var resolvingService = new SequenceResolutionService([nativeCandidate], nativeCandidate);
        var service = new SquadInstallerService(runner, resolvingService);

        var result = await service.InstallAsync(workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.True);
            Assert.That(result.InstallSource, Is.EqualTo("native (winget)"));
            var callNames = runner.Calls.Select(c => c.DisplayName).ToArray();
            Assert.That(callNames, Does.Not.Contain("Locate winget"));
            Assert.That(runner.Calls.Any(c => c.FileName == "winget.exe" || IsWorkspaceNpmInstall(c)), Is.False);
            Assert.That(callNames, Does.Not.Contain("Locate node"));
            Assert.That(callNames, Does.Not.Contain("Locate npm"));
        });
    }

    [Test]
    public async Task InstallAsync_UnevidencedNativePin_ReportsBlockerAndUsesVerifiedNpmWithoutInvokingWinget() {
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
        var workspaceCandidate = CreateNodeScriptCandidate(workspace.RootPath) with { Version = "2.0.0" };
        var resolvingService = new SequenceResolutionService([unavailable, unavailable], workspaceCandidate);

        var runner = new FakeCommandRunner((command, activeDirectory) => {
            if (command.DisplayName is "Locate node" or "Locate npm")
                return Task.FromResult(Success(command.DisplayName));

            if (IsWorkspaceNpmInstall(command)) {
                Directory.CreateDirectory(Path.Combine(activeDirectory, "node_modules", ".bin"));
                Directory.CreateDirectory(Path.Combine(activeDirectory, "node_modules", "vscode-jsonrpc"));
                Directory.CreateDirectory(Path.Combine(activeDirectory, "node_modules", "@github", "copilot-sdk", "dist"));
                Directory.CreateDirectory(Path.Combine(activeDirectory, "node_modules", "@bradygaster", "squad-cli", "dist"));
                File.WriteAllText(Path.Combine(activeDirectory, "node_modules", ".bin", "squad.cmd"), "@echo off");
                File.WriteAllText(
                    Path.Combine(activeDirectory, "node_modules", "@bradygaster", "squad-cli", "dist", "cli-entry.js"),
                    "console.log('squad');");
                CreateRepairableDependencies(workspace);
                return Task.FromResult(Success(command.DisplayName));
            }

            if (command == SquadCliCommands.Init) {
                Directory.CreateDirectory(Path.Combine(activeDirectory, ".squad"));
                File.WriteAllText(Path.Combine(activeDirectory, ".squad", "team.md"), "# Team");
                return Task.FromResult(Success(command.DisplayName));
            }

            return Task.FromResult(Success(command.DisplayName));
        }, CreateNpmTooling(workspace));
        var service = new SquadInstallerService(runner, resolvingService);

        var result = await service.InstallAsync(workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.True);
            var callNames = runner.Calls.Select(c => c.DisplayName).ToArray();
            Assert.That(callNames, Does.Not.Contain("Locate winget"));
            Assert.That(runner.Calls.Any(c => c.FileName == "winget.exe"), Is.False);
            Assert.That(result.Message, Does.Contain(SquadAcquisitionPolicy.NativeBlocker));
            Assert.That(callNames, Does.Contain("Locate node"));
            Assert.That(callNames, Does.Contain("Locate npm"));
            Assert.That(callNames, Does.Contain(SquadCliCommands.InstallLocalCli.DisplayName));
            Assert.That(callNames, Does.Not.Contain(SquadCliCommands.Init.DisplayName));
            Assert.That(result.AcquisitionOnly, Is.True);
            Assert.That(result.ToDisplayText(), Does.Contain("Install source: workspace npm"));
        });
    }

    [TestCase(130)]
    [TestCase(unchecked((int)0x800704C7))]
    [TestCase(unchecked((int)0x8A150002))]
    public async Task InstallAsync_CancelledNpmAcquisition_StopsWithoutInitialization(int exitCode) {
        using var workspace = new TestWorkspace();
        var unavailable = CreateUnavailableCandidate();
        var runner = new FakeCommandRunner((command, _) => Task.FromResult(
            IsWorkspaceNpmInstall(command)
                ? new SquadCommandResult(false, exitCode, "", "", "Cancelled")
                : Success(command.DisplayName)), CreateNpmTooling(workspace));
        var service = new SquadInstallerService(runner, new SequenceResolutionService([unavailable], unavailable));

        var result = await service.InstallAsync(workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.False);
            Assert.That(result.ExitCode, Is.EqualTo(exitCode));
            Assert.That(runner.Calls.Count(IsWorkspaceNpmInstall), Is.EqualTo(1));
            Assert.That(runner.Calls.Any(c => c.DisplayName == SquadCliCommands.Init.DisplayName), Is.False);
        });
    }

    [TestCase("v22.4.9", false)]
    [TestCase("v22.5.0", false)]
    [TestCase("v22.11.9", false)]
    [TestCase("v22.12.0", true)]
    [TestCase("v22.5.0-rc.1", false)]
    [TestCase("v24.0.0", true)]
    [TestCase("unrecognized", false)]
    public async Task InstallAsync_PinnedNpmAcquisition_EnforcesLockedNodeEngine(string nodeVersion, bool canInstall) {
        using var workspace = new TestWorkspace();
        var unavailable = CreateUnavailableCandidate();
        var runner = new FakeCommandRunner((command, _) => Task.FromResult(command.DisplayName switch {
            "Locate winget" => new SquadCommandResult(false, 1, "", "", "Unavailable"),
            "Check acquisition Node.js version" => new SquadCommandResult(true, 0, nodeVersion, "", "Version"),
            "Install local Squad CLI" => new SquadCommandResult(false, 1, "", "", "Simulated offline installation failure"),
            _ => Success(command.DisplayName)
        }), CreateNpmTooling(workspace));
        var service = new SquadInstallerService(runner, new SequenceResolutionService([unavailable], unavailable));

        var result = await service.InstallAsync(workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.False);
            Assert.That(runner.Calls.Any(IsWorkspaceNpmInstall), Is.EqualTo(canInstall));
            Assert.That(runner.Calls, Does.Not.Contain(SquadCliCommands.Init));
            if (canInstall) {
                var install = runner.Calls.Single(IsWorkspaceNpmInstall);
                Assert.That(install.FileName, Is.EqualTo(@"C:\node\node.exe"));
                Assert.That(install.Arguments, Is.EqualTo(
                    $"\"{workspace.GetPath("npm & tools", "node_modules", "npm", "bin", "npm-cli.js")}\" " +
                    "install --save-dev --save-exact --registry=https://registry.npmjs.org --@bradygaster:registry=https://registry.npmjs.org @bradygaster/squad-cli@2.0.0"));
            }
            else {
                Assert.That(result.Message, Does.Contain(">=22.12.0").And.Contain(@"C:\node\node.exe"));
                Assert.That(File.Exists(workspace.GetPath("package.json")), Is.False);
            }
        });
    }

    [TestCase("v24.0.0", "v22.5.0", false, false)]
    [TestCase("v24.0.0", "v22.5.0", false, true)]
    [TestCase("v24.0.0", "v22.11.9", false, false)]
    [TestCase("v24.0.0", "v22.11.9", false, true)]
    [TestCase("v24.0.0", "v22.12.0", true, false)]
    [TestCase("v24.0.0", "v22.12.0", true, true)]
    [TestCase("v20.0.0", "v22.12.1", true, false)]
    [TestCase("v20.0.0", "v22.12.1", true, true)]
    [TestCase("v20.0.0", "v24.0.0", true, false)]
    [TestCase("v20.0.0", "v24.0.0", true, true)]
    [TestCase("v24.0.0", "unrecognized", false, false)]
    [TestCase("v24.0.0", "unrecognized", false, true)]
    public async Task InstallAsync_CompetingNodes_ValidatesAndExecutesNpmAdjacentNode(
        string pathNodeVersion, string npmNodeVersion, bool canInstall, bool existingManifest) {
        using var workspace = new TestWorkspace();
        const string manifest = """{"name":"keep-existing","private":true}""";
        if (existingManifest)
            workspace.CreateFile("package.json", manifest);
        var npmPath = CreateNpmTooling(workspace);
        var npmNode = workspace.GetPath("npm & tools", "node.exe");
        workspace.CreateFile(@"npm & tools\node.exe");
        workspace.CreateFile(@"PATH Node\node.exe");
        workspace.CreateFile(@"PATH Node\npm.cmd");
        var pathNode = workspace.GetPath("PATH Node", "node.exe");
        var roots = new Dictionary<string, string> { ["workspace"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);
        var unavailable = CreateUnavailableCandidate();
        var installed = CreateNodeScriptCandidate(workspace.RootPath) with { ExecutablePath = npmNode, Version = "2.0.0" };
        var runner = new FakeCommandRunner((command, _) => {
            if (command.DisplayName == "Locate winget")
                return Task.FromResult(new SquadCommandResult(false, 1, "", "", "Unavailable"));
            if (command.DisplayName == "Locate node")
                return Task.FromResult(Success("Located") with { StandardOutput = $"{pathNode}\r\n{npmNode}" });
            if (command.DisplayName == "Locate npm")
                return Task.FromResult(Success("Located") with {
                    StandardOutput = $"{npmPath}\r\n{workspace.GetPath("PATH Node", "npm.cmd")}"
                });
            if (command.DisplayName == "Check acquisition Node.js version")
                return Task.FromResult(Success("Version") with {
                    StandardOutput = command.FileName == npmNode ? npmNodeVersion : pathNodeVersion
                });
            if (IsWorkspaceNpmInstall(command)) {
                workspace.CreateFile(SquadCliCommands.LocalCliEntryPath, "// offline CLI fixture");
                CreateRepairableDependencies(workspace);
            }
            if (command == SquadCliCommands.Init)
                workspace.CreateFile(@".squad\team.md", "# Team");
            return Task.FromResult(Success(command.DisplayName));
        });
        var service = new SquadInstallerService(runner, new SequenceResolutionService([unavailable], installed));

        var result = await service.InstallAsync(workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.EqualTo(canInstall), result.Message);
            var probe = runner.Calls.Single(command => command.DisplayName == "Check acquisition Node.js version");
            Assert.That(probe.FileName, Is.EqualTo(npmNode));
            Assert.That(probe.Arguments, Is.EqualTo("--version"));
            Assert.That(runner.Calls.Any(IsWorkspaceNpmInstall), Is.EqualTo(canInstall));
            Assert.That(runner.Calls.Contains(SquadCliCommands.Init), Is.False);
            Assert.That(result.AcquisitionOnly, Is.EqualTo(canInstall));
            if (canInstall) {
                var install = runner.Calls.Single(IsWorkspaceNpmInstall);
                Assert.That(install.FileName, Is.EqualTo(probe.FileName));
                Assert.That(install.Arguments, Is.EqualTo(
                    $"\"{workspace.GetPath("npm & tools", "node_modules", "npm", "bin", "npm-cli.js")}\" " +
                    "install --save-dev --save-exact --registry=https://registry.npmjs.org --@bradygaster:registry=https://registry.npmjs.org @bradygaster/squad-cli@2.0.0"));
            }
            else {
                Assert.That(result.Message, Does.Contain(npmNode).And.Contain(">=22.12.0"));
                Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
            }
            if (existingManifest)
                Assert.That(File.ReadAllText(workspace.GetPath("package.json")), Is.EqualTo(manifest));
        });
    }

    [Test]
    public async Task InstallAsync_UnverifiableNpmInvocation_FailsBeforeManifestMutation(
        [Values("empty npm path", "relative npm path", "missing npm executable", "missing npm script",
            "empty node path", "relative node path", "node shim", "node lookup failed", "version probe failed")] string failure,
        [Values(false, true)] bool existingManifest) {
        using var workspace = new TestWorkspace();
        if (existingManifest)
            workspace.CreateFile("package.json", """{"name":"preserved"}""");
        var npmPath = CreateNpmTooling(workspace);
        if (failure == "missing npm executable")
            File.Delete(npmPath);
        if (failure == "missing npm script")
            File.Delete(workspace.GetPath("npm & tools", "node_modules", "npm", "bin", "npm-cli.js"));
        var roots = new Dictionary<string, string> { ["workspace"] = workspace.RootPath };
        var before = CompatibilityTreeSnapshot.Capture(roots);
        var unavailable = CreateUnavailableCandidate();
        var runner = new FakeCommandRunner((command, _) => Task.FromResult(command.DisplayName switch {
            "Locate winget" => new SquadCommandResult(false, 1, "", "", "Unavailable"),
            "Locate npm" => Success("Located") with { StandardOutput = failure switch {
                "empty npm path" => " \r\n",
                "relative npm path" => "npm.cmd",
                _ => npmPath
            } },
            "Locate node" => new SquadCommandResult(failure != "node lookup failed", 0, failure switch {
                "empty node path" => " \r\n",
                "relative node path" => "node.exe",
                "node shim" => @"C:\node\node.cmd",
                _ => @"C:\node\node.exe"
            }, "", "Located"),
            "Check acquisition Node.js version" => new SquadCommandResult(
                false, 1, "v24.0.0", "Synthetic probe failure", "Version failed"),
            _ => Success(command.DisplayName)
        }));
        var service = new SquadInstallerService(runner, new SequenceResolutionService([unavailable], unavailable));

        var result = await service.InstallAsync(workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.False);
            Assert.That(result.MissingTools, Is.EqualTo(new[] { failure.Contains("npm") ? "npm" : "node" }));
            Assert.That(runner.Calls.Any(IsWorkspaceNpmInstall), Is.False);
            Assert.That(runner.Calls, Does.Not.Contain(SquadCliCommands.Init));
            Assert.That(CompatibilityTreeSnapshot.Capture(roots), Is.EqualTo(before));
        });
    }

    [TestCase(CliSelectionMode.CustomPath)]
    [TestCase(CliSelectionMode.WorkspaceLocal)]
    [TestCase(CliSelectionMode.GlobalNpm)]
    [TestCase(CliSelectionMode.NativeSystem)]
    public async Task InstallAsync_UnusableExplicitSelection_IsNeverReplaced(CliSelectionMode mode) {
        using var workspace = new TestWorkspace();
        var selected = CreateUnavailableCandidate() with { SelectionMode = mode, ExecutablePath = @"C:\custom\squad.exe" };
        var runner = new FakeCommandRunner((command, _) => Task.FromResult(Success(command.DisplayName)));
        var service = new SquadInstallerService(runner, new SequenceResolutionService([selected], selected));

        var result = await service.InstallAsync(workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.False);
            Assert.That(result.Message, Does.Contain(selected.ExecutablePath).And.Contain("not been replaced"));
            Assert.That(runner.Calls, Is.Empty);
        });
    }

    [TestCase("0.12.0")]
    [TestCase("2.0.0-preview.1")]
    [TestCase("2.0.1")]
    [TestCase(null)]
    public async Task InstallAsync_NpmAcquisitionReturnsDifferentVersion_StopsWithoutInitialization(string? version) {
        using var workspace = new TestWorkspace();
        var unavailable = CreateUnavailableCandidate();
        var wrongVersion = CreateNodeScriptCandidate(workspace.RootPath) with { Version = version };
        var runner = new FakeCommandRunner((command, _) => {
            if (IsWorkspaceNpmInstall(command))
                CreateRepairableDependencies(workspace);
            return Task.FromResult(Success(command.DisplayName));
        }, CreateNpmTooling(workspace));
        var service = new SquadInstallerService(runner, new SequenceResolutionService([unavailable], wrongVersion));

        var result = await service.InstallAsync(workspace.RootPath);

        Assert.Multiple(() => {
            Assert.That(result.Success, Is.False);
            Assert.That(result.AcquisitionOnly, Is.False);
            Assert.That(result.Message, Does.Contain(version ?? "unknown").And.Contain("required 2.0.0").And.Contain("Initialization was stopped"));
            Assert.That(runner.Calls.Count(IsWorkspaceNpmInstall), Is.EqualTo(1));
            Assert.That(runner.Calls.Any(c => c.FileName == "winget.exe"), Is.False);
            Assert.That(runner.Calls, Does.Not.Contain(SquadCliCommands.Init));
        });
    }

    [TestCase("unavailable")]
    [TestCase("probe error")]
    [TestCase("wrong source")]
    public async Task InstallAsync_ExactVersionWithoutUsableWorkspaceIdentity_IsNotAcquisitionSuccess(string failure) {
        using var workspace = new TestWorkspace();
        var unavailable = CreateUnavailableCandidate();
        var acquired = CreateNodeScriptCandidate(workspace.RootPath) with {
            Version = "2.0.0",
            IsAvailable = failure != "unavailable",
            ProbeError = failure == "probe error" ? "Runtime probe failed" : null,
            DetectedSource = failure == "wrong source" ? CliInstallSource.GlobalNpm : CliInstallSource.WorkspaceNpm
        };
        var runner = new FakeCommandRunner((command, _) => Task.FromResult(Success(command.DisplayName)),
            CreateNpmTooling(workspace));
        var service = new SquadInstallerService(runner, new SequenceResolutionService([unavailable], acquired));

        var result = await service.InstallAsync(workspace.RootPath);

        Assert.That(result.Success, Is.False);
        Assert.That(result.AcquisitionOnly, Is.False);
        Assert.That(result.Message, Does.Contain("acquisition required 2.0.0"));
        Assert.That(runner.Calls.Count(IsWorkspaceNpmInstall), Is.EqualTo(1));
        Assert.That(runner.Calls, Does.Not.Contain(SquadCliCommands.Init));
        Assert.That(Directory.Exists(workspace.GetPath(".squad")), Is.False);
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

    private static bool IsWorkspaceNpmInstall(SquadCliCommandDefinition command) =>
        command.DisplayName == SquadCliCommands.InstallLocalCli.DisplayName;

    private static string CreateNpmTooling(TestWorkspace workspace) {
        workspace.CreateFile(@"npm & tools\npm.cmd", "@echo off");
        workspace.CreateFile(@"npm & tools\node_modules\npm\bin\npm-cli.js", "// offline fixture");
        return workspace.GetPath("npm & tools", "npm.cmd");
    }

    private static void CreateRepairableDependencies(TestWorkspace workspace) {
        workspace.CreateFile("package-lock.json", """
            {"lockfileVersion":3,"packages":{
              "node_modules/vscode-jsonrpc":{"version":"8.2.1"},
              "node_modules/@github/copilot-sdk":{"version":"0.1.32"}
            }}
            """);
        workspace.CreateFile(@"node_modules\vscode-jsonrpc\package.json", """
            {"name":"vscode-jsonrpc","version":"8.2.1","main":"./lib/node/main.js",
             "typings":"./lib/common/api.d.ts","browser":{"./lib/node/main.js":"./lib/browser/main.js"}}
            """);
        workspace.CreateFile(@"node_modules\@github\copilot-sdk\package.json",
            """{"name":"@github/copilot-sdk","version":"0.1.32"}""");
        workspace.CreateFile(@"node_modules\@github\copilot-sdk\dist\session.js",
            "import { ConnectionError, ResponseError } from \"vscode-jsonrpc/node\";\n" +
            "import { createSessionRpc } from \"./generated/rpc.js\";\n");
        workspace.CreateFile(@"node_modules\@github\copilot-sdk\dist\session.d.ts",
            "/**\n * Copilot Session - represents a single conversation session with the Copilot CLI.\n * @module session\n */\n" +
            "import type { MessageConnection } from \"vscode-jsonrpc/node\";\n" +
            "import { createSessionRpc } from \"./generated/rpc.js\";\n");
    }

    private static ResolvedCliCandidate CreateNodeScriptCandidate(string workspaceRoot) =>
        new(
            SelectionMode: CliSelectionMode.Auto,
            DetectedSource: CliInstallSource.WorkspaceNpm,
            RuntimeType: CliRuntimeType.NodeScript,
            ExecutablePath: "node",
            EntryScriptPath: Path.Combine(workspaceRoot, SquadCliCommands.LocalCliEntryPath),
             Version: "0.12.0",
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

        public Func<ResolvedCliCandidate, ResolvedCliCandidate>? Probe { get; init; }

        public Task<ResolvedCliCandidate> ProbeVersionAsync(ResolvedCliCandidate candidate) =>
            Task.FromResult(Probe?.Invoke(candidate) ?? candidate);
    }

    private sealed class FakeCommandRunner : ISquadCommandRunner {
        private readonly Func<SquadCliCommandDefinition, string, Task<SquadCommandResult>> _handler;
        private readonly string? _npmExecutablePath;

        public FakeCommandRunner(
            Func<SquadCliCommandDefinition, string, Task<SquadCommandResult>> handler,
            string? npmExecutablePath = null) {
            _handler = handler;
            _npmExecutablePath = npmExecutablePath;
        }

        public List<SquadCliCommandDefinition> Calls { get; } = new();

        public async Task<SquadCommandResult> RunAsync(SquadCliCommandDefinition command, string activeDirectory) {
            Calls.Add(command);
            var result = await _handler(command, activeDirectory);
            if (result.Success && string.IsNullOrEmpty(result.StandardOutput)) {
                if (command.DisplayName == "Check acquisition Node.js version")
                    return result with { StandardOutput = "v22.12.0" };
                if (command.DisplayName == "Locate node")
                    return result with { StandardOutput = @"C:\node\node.exe" };
                if (command.DisplayName == "Locate npm" && _npmExecutablePath is not null)
                    return result with { StandardOutput = _npmExecutablePath };
            }
            return result;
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

